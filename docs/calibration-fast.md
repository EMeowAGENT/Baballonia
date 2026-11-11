# Fast eye calibration (Linux fork)

This fork shortens the interactive calibration and avoids retraining the whole
eye model for routine re-calibration. The full trainer remains available.

## Calibration routines

| Routine | Tutorial | Capture | Training |
| --- | --- | --- | --- |
| Gaze only | 5 s | 30 s gaze | affine (default) or gaze-only retrain |
| Basic | 5 s | 45 s gaze | affine / gaze-only retrain; blink only when PFLD is disabled |
| Quick | 5 s | 20 s gaze | same as Basic |
| Blink only | 4 s | 15 s blink | blink retrain |

A gaze capture is rejected before training when it has fewer than 300 frames or
when the 1st–99th percentile pitch/yaw span is below 20°. Move your head slowly
through the full range while keeping your eyes on the centre target.

`brow` is no longer trained or exported. The runtime only consumes the six
gaze/lid channels; the merged ONNX contains gaze + blink (eight names, six of
which are used).

## Fast affine gaze calibration (default)

`AppSettings_UseAffineGazeCalibration` (default `true`, settings page: **Fast
Gaze Calibration**) collects the raw model output and the HMD gaze labels
during the short capture, then fits a per-eye 2×3 affine correction:

- no PyTorch run, no model swap, no processing-loop pause;
- the fit is applied after the eyelid enhancer and before the OneEuro filter;
- it is validated on a time-based holdout; if it does not improve, or the
  current calibration is already good enough, the capture is accepted without
  changing anything;
- on a rejected fit the normal trainer runs as a fallback;
- the state is bound to the active eye-model MD5 and is ignored after a full
  retrain (the retrain path also clears it explicitly).

The state is stored under `GazeCalibrationState` in `LocalSettings.json`. Use
the settings toggle to force a full retrain, or delete the key to reset.

## Training changes

When the full trainer runs:

- `trainer/main.py` accepts `--parts`, `--epochs`, `--min-steps`,
  `--warm-start`, `--progress-every`;
- only the requested parts are trained; per-part weights and a data hash are
  cached in `~/.config/ProjectBabble/Trainer/parts/`;
- unchanged data skips retraining, and warm start reuses the cached weights with
  a lower LR;
- the newest ~15% of frames form a holdout; training stops after three
  non-improving validation checks;
- a missing blink submodel is trained as a fallback so the merged ONNX is always
  valid.

## Runtime

- Face and eye pipelines run on a dedicated worker thread instead of the
  Avalonia UI thread; preview frames are cloned and marshalled to the UI.
- Gaze uses a faster OneEuro cutoff than the eyelid channels. The defaults are
  `AppSettings_EyeOneEuroGazeMinFreqCutoff=4` and
  `AppSettings_EyeOneEuroGazeSpeedCutoff=2`; the existing
  `AppSettings_OneEuro*` values still control the lids and face.
- PaperTracker JPEG decoding runs on a per-camera worker; the UDP receive thread
  only enqueues the newest frame.
- On Linux the managed ONNX Runtime is 1.29.0 to match the system
  `onnxruntime-cuda` package. The provider loader preloads `libcudnn.so.9` with
  `RTLD_GLOBAL` because the Arch `onnxruntime-cuda` build omits that
  `DT_NEEDED` entry. CUDA failures now log the real exception and the active
  providers.

## Host verification

CUDA cannot be validated inside the build sandbox. After rebuilding and
installing the package, check the log for:

```
Preloaded libcudnn.so.9 for the CUDA Execution Provider
Initialized ExecutionProvider: CUDA for ...
faceModel.onnx: execution provider CUDAExecutionProvider requested; ...
```

`lsof` should show `/usr/lib/libonnxruntime.so.1.29.0` and
`libonnxruntime_providers_cuda.so`. If the CUDA provider still fails, the
exception text is now in the log.
