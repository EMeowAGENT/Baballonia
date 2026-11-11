print("Importing...")
import argparse
import copy
import hashlib
import json
import math
import os
import random
import shutil
import struct
import sys
import tempfile
import time

import babble_data
import numpy as np
from PIL import Image
from tqdm import tqdm
import cv2
import torch.nn as nn

import multiprocessing
multiprocessing.freeze_support()
import torch
import torch.optim as optim
from torch.utils.data import Dataset, DataLoader
from torch.optim.lr_scheduler import LambdaLR, CosineAnnealingLR

from trainer_distsampler import read_capture_file

from models import MicroChad, MultiInputMergedMicroChad
import torch.nn.functional as F
import torch
import random
import sys
import random

random.seed(42)
torch.manual_seed(42)
np.random.seed(42)

device = None
if sys.platform == 'win32':
    try:
        import torch_directml
        device = torch_directml.device()
    except:
        device = torch.device("cpu")
elif sys.platform == "darwin":
    # Apple. TODO: verify this works.
    if torch.backends.mps.is_available():
        device = torch.device("mps")
elif sys.platform.startswith("linux"):
    # Linux. Assume no DirectML, just use whatever is available.
    if torch.cuda.is_available():
        # This also may include ROCm, it's just opaque.
        device = torch.device("cuda")
# Fall back to CPU
if device is None:
    device = torch.device("cpu")

# ---------------------------------------------------------------------------
# Command line
# ---------------------------------------------------------------------------

DEFAULT_PARTS = "gaze,blink"


def parse_args(argv=None):
    parser = argparse.ArgumentParser(
        description="Train the Babble eye model subnets and export a merged ONNX model.",
        epilog=(
            "The positional arguments match the legacy BabbleTrainer invocation. "
            "With no optional arguments the trainer still performs a full "
            "gaze+blink run using the historical step counts."
        ),
    )
    parser.add_argument("input", help="input capture .bin (user_cal.bin)")
    parser.add_argument("output", help="output ONNX path")
    parser.add_argument(
        "--parts",
        default=DEFAULT_PARTS,
        help=f"comma separated submodels to train (default: {DEFAULT_PARTS}); "
             "the exported model always contains gaze+blink",
    )
    parser.add_argument(
        "--epochs",
        type=int,
        default=None,
        help="target epochs used to derive the step count; omit to use the "
             "historical fixed step counts (1000 gaze / 1600 blink)",
    )
    parser.add_argument(
        "--min-steps",
        type=int,
        default=200,
        help="minimum number of optimizer steps per part (default: 200)",
    )
    parser.add_argument(
        "--warm-start",
        action="store_true",
        help="load cached per-part weights and continue with a lower LR",
    )
    parser.add_argument(
        "--progress-every",
        type=int,
        default=25,
        help="print one progress line every N batches (default: 25)",
    )
    args = parser.parse_args(argv)

    args.parts = [part.strip().lower() for part in args.parts.split(",") if part.strip()]
    if not args.parts:
        parser.error("--parts must name at least one part")

    unknown = [part for part in args.parts if part not in PART_SPECS]
    if unknown:
        parser.error(
            f"unsupported part(s): {', '.join(unknown)}; "
            f"supported: {', '.join(PART_SPECS)} (brow is not exported)"
        )
    if args.epochs is not None and args.epochs <= 0:
        parser.error("--epochs must be positive")
    if args.min_steps <= 0:
        parser.error("--min-steps must be positive")
    if args.progress_every <= 0:
        parser.error("--progress-every must be positive")

    # De-duplicate while preserving order.
    args.parts = list(dict.fromkeys(args.parts))
    return args


# We want to store the temporary '.pth'-files somewhere before we can
# merge them later. Usually it's fine to put it next to the binary but
# some setups may want to overwrite this. E.g. the binary is stored
# in a immutable location such as system installs.
tmp_dir = tempfile.TemporaryDirectory(prefix="babble-trainer")

# Per-part checkpoints live in a writable workspace. Baballonia starts the
# trainer with its working directory set to ~/.config/ProjectBabble/Trainer,
# so this is user-writable even when the binary itself is in /usr or /opt.
WORKSPACE = os.environ.get("BABBLE_TRAINER_WORKSPACE") or os.getcwd()
PARTS_DIR = os.path.join(WORKSPACE, "parts")
STATE_PATH = os.path.join(PARTS_DIR, "state.json")
os.makedirs(PARTS_DIR, exist_ok=True)

# ---------------------------------------------------------------------------
# Dataset selection
# ---------------------------------------------------------------------------

FLAG_GOOD_DATA = 1 << 30
FLAG_GAZE_DATA = 1 << 0
FLAG_IN_MOVEMENT = 1 << 25

# Frame tuple layout from read_capture_file:
#   [0] 17 label floats (index 16 = routine state)
#   [1] full frame JPEG
#   [2] right-eye JPEG
#   [3] timestamp (ms)
#   [4] cascade crop triplets
LABEL_DISTANCE = 2
LABEL_LEFT_PITCH = 5
LABEL_LEFT_YAW = 6
LABEL_RIGHT_PITCH = 7
LABEL_RIGHT_YAW = 8
LABEL_LEFT_LID = 9
LABEL_RIGHT_LID = 10
LABEL_WIDEN = 13
LABEL_SQUINT = 14
LABEL_STATE = 16

# Each part maps to one MicroChad submodel with this many outputs.
# The exported ONNX always contains gaze (2) and blink (2); brow was dropped
# because DefaultInferenceRunner only consumes the six gaze/lid channels.
PART_SPECS = {
    "gaze": {
        "size": 2,
        "label_idx": None,  # side dependent, filled per call
        "batch_size": 128,
        "lr": 1e-3,
        "legacy_steps": 1000,
        "gaze_correction": True,
        "noise_aug": False,
        "output_names": ["EyePitch", "EyeYaw"],
    },
    "blink": {
        "size": 2,
        "label_idx": None,
        "batch_size": 16,
        "lr": 5e-5,
        "legacy_steps": 1600,
        "gaze_correction": False,
        "noise_aug": True,
        "output_names": ["EyeLid", "EyeWiden"],
    },
}

PART_LABEL_INDICES = {
    "gaze": {"left": [LABEL_LEFT_PITCH, LABEL_LEFT_YAW],
             "right": [LABEL_RIGHT_PITCH, LABEL_RIGHT_YAW]},
    # Blink labels are closedness: 0.3 = open, 1.0 = closed. Keep the two eyes
    # independent so unilateral winks are learnable. The second output is the
    # (unused by the runtime) widen channel.
    "blink": {"left": [LABEL_LEFT_LID, LABEL_WIDEN],
              "right": [LABEL_RIGHT_LID, LABEL_WIDEN]},
}

ARGS = parse_args()

print(f"Workspace: {WORKSPACE}")
print(f"Training parts: {', '.join(ARGS.parts)}")

print("Preparing dataset...")
cap = read_capture_file(ARGS.input)

HOLDOUT_FRACTION = 0.15
EVAL_INTERVAL = 50
EARLY_STOP_PATIENCE = 3
MAX_STEPS = 400


def compute_steps(dataset_count, epochs, batch_size, min_steps=200, max_steps=MAX_STEPS):
    """Derive an optimizer-step budget from the dataset size and target epochs.

    Kept as a pure function so the C# side and tests can reason about the same
    numbers. The upper clamp prevents an unexpectedly large capture from
    turning a quick calibration into a multi-minute training run.
    """
    if epochs is None:
        return None
    if dataset_count <= 0:
        return min_steps
    raw = math.ceil((dataset_count * epochs) / max(1, batch_size))
    return max(min_steps, min(max_steps, raw))


def split_capture(frames, holdout_fraction=HOLDOUT_FRACTION):
    """Split by time: the newest frames are held out for validation."""
    ordered = sorted(frames, key=lambda frame: frame[3])
    if len(ordered) < 2:
        return ordered, []
    cut = int(len(ordered) * (1.0 - holdout_fraction))
    cut = max(1, min(len(ordered) - 1, cut))
    return ordered[:cut], ordered[cut:]


def jpeg_triplet(frame, side):
    index = 1 if side == "left" else 2
    return [frame[1], frame[4][2][index], frame[4][1][index], frame[4][0][index]]


def classify_frame(kind, frame, allow_any_good=False):
    """Return ('pos'|'neg', labels) for a frame selected by this part."""
    labels = list(frame[0])
    state = int(labels[LABEL_STATE])
    if not (state & FLAG_GOOD_DATA):
        return None

    if kind == "gaze":
        if not allow_any_good:
            # Gaze capture marks its frames with FLAG_ROUTINE_BIT1 and the
            # capture step writes lid=1. Blink frames also set ROUTINE_BIT1 in
            # some routines, so require open lids here; otherwise they inject
            # zero gaze labels into the gaze model.
            if not (state & FLAG_GAZE_DATA):
                return None
            if labels[LABEL_LEFT_LID] < 0.5 or labels[LABEL_RIGHT_LID] < 0.5:
                return None
        return "pos", labels

    if kind == "blink":
        left_closed = labels[LABEL_LEFT_LID] < 0.5
        right_closed = labels[LABEL_RIGHT_LID] < 0.5

        labels[LABEL_LEFT_LID] = 0.3
        labels[LABEL_RIGHT_LID] = 0.3
        if labels[LABEL_SQUINT] > 0.5:
            labels[LABEL_LEFT_LID] = 0.7
            labels[LABEL_RIGHT_LID] = 0.7
        elif labels[LABEL_WIDEN] > 0.5:
            labels[LABEL_LEFT_LID] = 0.0
            labels[LABEL_RIGHT_LID] = 0.0
        else:
            if left_closed:
                labels[LABEL_LEFT_LID] = 1.0
            if right_closed:
                labels[LABEL_RIGHT_LID] = 1.0

        is_blink = (
            labels[LABEL_SQUINT] > 0.5
            or labels[LABEL_WIDEN] > 0.5
            or left_closed
            or right_closed
        )
        return ("pos" if is_blink else "neg"), labels

    raise ValueError(f"unknown part {kind}")


class PartData:
    """Training and validation views for one part/side combination."""

    def __init__(self, kind, side, train_frames, val_frames, allow_any_good=False):
        self.kind = kind
        self.side = side
        self.allow_any_good = allow_any_good

        self.train_pos, self.train_neg, train_pos_labels, train_neg_labels, train_hash = \
            self._collect(train_frames, allow_any_good)
        self.val_pos, self.val_neg, val_pos_labels, val_neg_labels, val_hash = \
            self._collect(val_frames, allow_any_good)
        # Include the holdout frames in the cache key; otherwise a new capture
        # that only changes the newest frames could incorrectly skip training.
        self.data_hash = train_hash + ":" + val_hash

        self.train_loader, self.train_labels, self.train_count = self._make_loader(
            self.train_pos, self.train_neg, train_pos_labels, train_neg_labels)
        self.val_loader, self.val_labels, self.val_count = self._make_loader(
            self.val_pos, self.val_neg, val_pos_labels, val_neg_labels)

    def _collect(self, frames, allow_any_good):
        pos, neg, pos_labels, neg_labels = [], [], [], []
        digest = hashlib.sha256()
        digest.update(self.kind.encode("utf-8"))
        digest.update(self.side.encode("utf-8"))
        for frame in frames:
            result = classify_frame(self.kind, frame, allow_any_good)
            if result is None:
                continue
            bucket, labels = result
            digest.update(struct.pack("<Q", int(frame[3])))
            digest.update(struct.pack("<I", len(frame[1])))
            digest.update(np.asarray(labels, dtype=np.float32).tobytes())
            if bucket == "pos":
                pos.append(jpeg_triplet(frame, self.side))
                pos_labels.append(labels)
            else:
                neg.append(jpeg_triplet(frame, self.side))
                neg_labels.append(labels)
        return pos, neg, pos_labels, neg_labels, digest.hexdigest()

    def _make_loader(self, pos, neg, pos_labels, neg_labels):
        if not pos and not neg:
            return None, None, 0

        if not pos:
            # Only open/negative frames available (typical gaze-only capture
            # used as the blink fallback). Train on those with "open" labels so
            # the exported blink head is still valid.
            labels = np.zeros((1, max(len(neg), 1), 17), dtype=np.float32)
            if neg_labels:
                labels[0, :len(neg_labels)] = np.asarray(neg_labels, dtype=np.float32)
            loader = babble_data.Loader(
                jpeg_datasets=[neg],
                dataset_probs=[1.0],
            )
            return loader, labels, len(neg)

        if not neg:
            labels = np.zeros((1, max(len(pos), 1), 17), dtype=np.float32)
            labels[0, :len(pos_labels)] = np.asarray(pos_labels, dtype=np.float32)
            loader = babble_data.Loader(
                jpeg_datasets=[pos],
                dataset_probs=[1.0],
            )
            return loader, labels, len(pos)

        labels = np.zeros((2, max(len(pos), len(neg), 1), 17), dtype=np.float32)
        labels[0, :len(pos_labels)] = np.asarray(pos_labels, dtype=np.float32)
        labels[1, :len(neg_labels)] = np.asarray(neg_labels, dtype=np.float32)
        loader = babble_data.Loader(
            jpeg_datasets=[pos, neg],
            dataset_probs=[0.33333, 0.66666],
        )
        return loader, labels, len(pos) + len(neg)


def get_part_data(kind, side, frames_train, frames_val, allow_any_good=False):
    data = PartData(kind, side, frames_train, frames_val, allow_any_good)
    if data.train_count == 0 and not allow_any_good:
        # Fall back to using every good frame. This matters for blink-only
        # routines (no gaze.bin yet) and for the minimal blink fallback when
        # PFLD owns the lid channels.
        print(f"No dedicated {kind}/{side} frames; falling back to all good frames")
        data = PartData(kind, side, frames_train, frames_val, allow_any_good=True)
    if data.train_count == 0:
        raise RuntimeError(
            f"No training frames found for {kind}/{side}. "
            "Re-run calibration or check that the capture file contains valid frames."
        )
    return data


# ---------------------------------------------------------------------------
# Checkpoint state / caching
# ---------------------------------------------------------------------------


def load_state():
    try:
        with open(STATE_PATH, "r", encoding="utf-8") as handle:
            state = json.load(handle)
            return state if isinstance(state, dict) else {}
    except (OSError, ValueError):
        return {}


def save_state(state):
    os.makedirs(PARTS_DIR, exist_ok=True)
    temporary = STATE_PATH + ".tmp"
    with open(temporary, "w", encoding="utf-8") as handle:
        json.dump(state, handle, indent=2, sort_keys=True)
    os.replace(temporary, STATE_PATH)


def part_cache_path(kind, side):
    return os.path.join(PARTS_DIR, f"model_{kind}_{side}.pth")


def part_tmp_path(kind, side):
    return os.path.join(tmp_dir.name, f"model_{kind}_{side}.pth")


# ---------------------------------------------------------------------------
# Training
# ---------------------------------------------------------------------------


def build_lr_scheduler(optimizer, steps, do_warmup, do_cooldown):
    def warmup_fn(step):
        x = step / max(1.0, steps / 10)
        return min(1.0, (np.arctanh(1 - (x * 1.4 * np.pi) + 1) + 1) / 2)

    def warmed_up_fn(step):
        return 1.0

    def cooldown_fn(step):
        x = step / max(1.0, steps)
        return min(1.0, -np.arctanh(x / 1.4) + 1)

    if do_cooldown:
        return LambdaLR(optimizer, lr_lambda=cooldown_fn)
    if do_warmup:
        return LambdaLR(optimizer, lr_lambda=warmup_fn)
    return LambdaLR(optimizer, lr_lambda=warmed_up_fn)


def evaluate(model, loader, labels, label_idx, batch_size, gaze_correction, batches=4):
    if loader is None or labels is None:
        return None

    batch_np = np.empty((batch_size, 4, 128, 128), dtype=np.float32)
    batch_idx = np.empty((batch_size, 2), dtype=np.int64)

    model.eval()
    total = 0.0
    count = 0
    with torch.no_grad():
        for _ in range(batches):
            loader.fill_batch(batch_np, batch_idx)
            set_mask = batch_idx[:, 0]
            label_mask = batch_idx[:, 1]
            batch_labels = labels[set_mask, label_mask][:, label_idx]
            if gaze_correction:
                batch_labels = (batch_labels + 45) / 90

            batch_labels = torch.clip(
                torch.tensor(batch_labels, device=device), 0, 1)
            batch_inputs = torch.clip(
                torch.tensor(batch_np, device=device), 0, 1)
            loss = F.mse_loss(model(batch_inputs), batch_labels)
            total += float(loss) * len(batch_labels)
            count += len(batch_labels)
    model.train()
    return total / max(count, 1)


def train_model(kind, side, data, steps, lr, batch_size, gaze_correction,
                noise_aug, warm_start, progress_every, force=False):
    """Train one part/side. Returns (trained, average_loss)."""
    spec = PART_SPECS[kind]
    label_idx = PART_LABEL_INDICES[kind][side]
    class_count = spec["size"]

    cache_path = part_cache_path(kind, side)
    state = load_state()
    state_key = f"{kind}_{side}"
    data_hash = data.data_hash + ":" + str(ARGS.epochs) + ":" + str(ARGS.min_steps)

    if (not force and os.path.exists(cache_path)
            and state.get(state_key, {}).get("hash") == data_hash):
        print(f"Skipping {kind}/{side}: data unchanged since last training")
        return False, float(state[state_key].get("loss", 0.0))

    loader = data.train_loader
    all_labels = data.train_labels
    dataset_count = data.train_count

    BATCH_SIZE = batch_size
    NUM_WORKERS = 16
    QUEUE_SIZE = 2048
    loader.start(NUM_WORKERS, QUEUE_SIZE)

    print(f"\nTraining {side} {kind} ({dataset_count} frames, {steps} steps)...")
    print("Setting up training...")

    model = MicroChad(out_count=class_count).to(device)

    loaded_warm_start = False
    if warm_start and os.path.exists(cache_path):
        try:
            model.load_state_dict(torch.load(cache_path, weights_only=False, map_location=device))
            loaded_warm_start = True
            # A warm start only needs small corrections.
            lr = min(lr, 1e-4)
            print(f"Warm start from {cache_path} (lr={lr:g})")
        except Exception as exc:  # noqa: BLE001 - keep the old checkpoint usable
            print(f"Could not warm start from {cache_path}: {exc}")

    optimizer = torch.optim.AdamW(model.parameters(), lr=lr)
    scheduler = build_lr_scheduler(
        optimizer, steps,
        do_warmup=not loaded_warm_start,
        do_cooldown=not loaded_warm_start,
    )

    batch_np = np.empty((BATCH_SIZE, 4, 128, 128), dtype=np.float32)
    batch_idx = np.empty((BATCH_SIZE, 2), dtype=np.int64)

    best_state = None
    best_loss = float("inf")
    bad_checks = 0
    running_loss = 0.0
    running_count = 0
    last_loss = 0.0
    eval_count = 0
    trained_steps = 0

    has_validation = data.val_loader is not None and data.val_count > 0
    if has_validation:
        data.val_loader.start(4, 256)

    for i in range(steps):
        optimizer.zero_grad()
        loader.fill_batch(batch_np, batch_idx)

        set_mask = batch_idx[:, 0]
        label_mask = batch_idx[:, 1]
        labels = all_labels[set_mask, label_mask][:, label_idx]

        if gaze_correction:
            labels = (labels + 45) / 90

        labels = torch.tensor(labels, device=device)
        inputs = torch.tensor(batch_np, device=device)

        if noise_aug:
            if random.random() > 0.8:
                labels = torch.rand_like(labels)
                inputs = torch.rand_like(inputs)
                is_rand_batch = True
            else:
                labels += torch.randn_like(labels) * 0.1
                inputs += torch.randn_like(inputs) * 0.1
                is_rand_batch = False
        else:
            is_rand_batch = False

        labels = torch.clip(labels, 0, 1)
        inputs = torch.clip(inputs, 0, 1)
        loss = F.mse_loss(model(inputs), labels)

        if not is_rand_batch:
            running_loss += float(loss.detach())
            running_count += 1

        loss.backward()
        optimizer.step()
        scheduler.step()
        trained_steps = i + 1
        last_loss = float(loss.detach())

        if (i + 1) % progress_every == 0 or i == steps - 1:
            average = running_loss / max(1, running_count)
            print("Batch %u/%u, Loss: %.6f" % (i + 1, steps, average), flush=True)
            running_loss = 0.0
            running_count = 0

        # Holdout validation and early stopping. The newest ~15% of frames are
        # never shown to the optimizer, so this is a genuine holdout.
        if has_validation and (i + 1) % EVAL_INTERVAL == 0:
            eval_count += 1
            validation_loss = evaluate(
                model, data.val_loader, data.val_labels, label_idx,
                BATCH_SIZE, gaze_correction)
            if validation_loss is not None:
                improved = validation_loss < best_loss - 1e-5
                print(
                    "Validation %u: loss %.6f%s"
                    % (eval_count, validation_loss, " (best)" if improved else ""),
                    flush=True,
                )
                if improved:
                    best_loss = validation_loss
                    best_state = copy.deepcopy(model.state_dict())
                    bad_checks = 0
                else:
                    bad_checks += 1
                    if bad_checks >= EARLY_STOP_PATIENCE:
                        print(
                            f"Early stopping at step {i + 1}/{steps} "
                            f"(no improvement for {bad_checks} checks)",
                            flush=True,
                        )
                        break

    loader.stop()
    if has_validation:
        data.val_loader.stop()

    weights = best_state if best_state is not None else model.state_dict()
    torch.save(weights, part_tmp_path(kind, side))
    torch.save(weights, cache_path)

    avg_loss = best_loss if best_loss != float("inf") else last_loss
    state[state_key] = {
        "hash": data_hash,
        "loss": avg_loss,
        "steps": trained_steps,
        "frames": dataset_count,
        "epochs": ARGS.epochs,
        "updated": int(time.time()),
    }
    save_state(state)

    print(
        f"Saved {kind}/{side} weights to {cache_path} "
        f"(steps={trained_steps}, loss={avg_loss:.6f})"
    )
    cv2.destroyAllWindows()
    return True, avg_loss


# ---------------------------------------------------------------------------
# ONNX merge
# ---------------------------------------------------------------------------


def load_part_weights(kind, side):
    for path in (part_tmp_path(kind, side), part_cache_path(kind, side)):
        if os.path.exists(path):
            return torch.load(path, weights_only=False, map_location="cpu")
    return None


def merge_models(names=None, sizes=None, output_names=None):
    """Export the merged ONNX.

    Defaults to gaze+blink only. Brow is intentionally absent: the runtime
    consumes just the six gaze/lid channels. Cached weights are used for any
    part that was skipped in this run (or trained by an earlier calibration).
    """
    if names is None:
        names = ["gaze", "blink"]
        sizes = [PART_SPECS[name]["size"] for name in names]
        output_names = [PART_SPECS[name]["output_names"] for name in names]

    modelsL = []
    modelsR = []

    all_names = []
    for side in ["left", "right"]:
        for name in output_names:
            for subname in name:
                all_names.append(side + subname)

    for name, size in zip(names, sizes):
        left_state = load_part_weights(name, "left")
        right_state = load_part_weights(name, "right")
        if left_state is None or right_state is None:
            raise RuntimeError(
                f"No weights available for {name}; train it or keep a cached "
                f"checkpoint in {PARTS_DIR}"
            )

        left = MicroChad(out_count=size).to("cpu")
        right = MicroChad(out_count=size).to("cpu")
        left.load_state_dict(left_state)
        right.load_state_dict(right_state)
        modelsL.append(left)
        modelsR.append(right)

    merged = MultiInputMergedMicroChad(modelsL, modelsR).cpu().eval()
    torch.onnx.export(
        merged,
        torch.randn(1, 8, 128, 128),
        ARGS.output,
        export_params=True,
        opset_version=18,
        do_constant_folding=True,
        input_names=['input'],
        output_names=['output'],
        dynamic_axes={
            'input': {0: 'batch_size'},
            'output': {0: 'batch_size'}
        },
        dynamo=True,
        external_data=False
    )

    model = onnx.load(ARGS.output)
    names_json = json.dumps(all_names)
    meta_prop = model.metadata_props.add()
    meta_prop.key = 'blendshape_names'
    meta_prop.value = names_json

    onnx.save(model, ARGS.output)


print("Starting up babble data loader...")
import numpy as np
import torch
import torch.nn.functional as F
from torch.optim.lr_scheduler import LambdaLR
from tqdm import tqdm
import random
import cv2
import onnx
import json


def main():
    train_frames, validation_frames = split_capture(cap)
    print(
        f"Capture: {len(cap)} frames, {len(train_frames)} train / "
        f"{len(validation_frames)} holdout"
    )

    part_data = {}
    trained_any = []

    total_runs = len(ARGS.parts) * 2
    run_index = 0

    for kind in ARGS.parts:
        spec = PART_SPECS[kind]
        for side in ["left", "right"]:
            run_index += 1
            data = get_part_data(kind, side, train_frames, validation_frames)
            part_data[(kind, side)] = data

            if ARGS.epochs is None:
                steps = spec["legacy_steps"]
            else:
                # Blink has a much smaller effective dataset and converges in
                # fewer epochs; give it roughly 60% of the gaze budget.
                epochs = ARGS.epochs if kind == "gaze" else max(2, round(ARGS.epochs * 0.6))
                steps = compute_steps(
                    data.train_count, epochs, spec["batch_size"], ARGS.min_steps)

            print("\n=== Epoch %d/%d ===\n" % (run_index, total_runs), flush=True)
            start = time.time()
            trained, loss = train_model(
                kind, side, data, steps,
                lr=spec["lr"],
                batch_size=spec["batch_size"],
                gaze_correction=spec["gaze_correction"],
                noise_aug=spec["noise_aug"],
                warm_start=ARGS.warm_start,
                progress_every=ARGS.progress_every,
            )
            if trained:
                trained_any.append((kind, side))
            print(
                "\nEpoch %d/%d completed in %.2fs. Average loss: %.6f\n"
                % (run_index, total_runs, time.time() - start, loss),
                flush=True,
            )

    # The runtime needs both gaze and blink. If a part was intentionally left
    # out (e.g. PFLD owns the lids and only gaze was trained) reuse its cache.
    # On a machine with no cache at all, train a minimal valid fallback so we
    # never export a broken ONNX.
    for kind in ["gaze", "blink"]:
        missing = [side for side in ["left", "right"]
                   if load_part_weights(kind, side) is None]
        if not missing:
            continue
        print(
            f"No cached {kind} checkpoint for {', '.join(missing)}; "
            f"training a minimal fallback",
            flush=True,
        )
        for side in missing:
            if (kind, side) not in part_data:
                part_data[(kind, side)] = get_part_data(
                    kind, side, train_frames, validation_frames)
            data = part_data[(kind, side)]
            train_model(
                kind, side, data, max(150, ARGS.min_steps),
                lr=PART_SPECS[kind]["lr"],
                batch_size=PART_SPECS[kind]["batch_size"],
                gaze_correction=PART_SPECS[kind]["gaze_correction"],
                noise_aug=PART_SPECS[kind]["noise_aug"],
                warm_start=False,
                progress_every=ARGS.progress_every,
                force=True,
            )

    merge_models()

    print("\nTraining completed successfully!\n", flush=True)
    tmp_dir.cleanup()


if __name__ == "__main__":
    main()
