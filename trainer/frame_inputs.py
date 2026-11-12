"""Pure helpers for building the trainer's per-eye image inputs.

Kept in a side-effect free module so the channel layout can be unit tested
without importing ``main.py`` (which parses arguments and reads a capture file
at import time).
"""


def jpeg_triplet(frame, side):
    """Return the four temporal JPEG channels for one eye.

    ``frame`` is an entry from ``trainer_distsampler.read_capture_file``:

    - ``frame[1]``: current LeftJpeg
    - ``frame[2]``: current RightJpeg
    - ``frame[4]``: previous frame tuples ordered (3 ago, 2 ago, 1 ago)

    The runtime (``ImageCollector``) feeds the model newest-to-oldest, and the
    current channel must belong to the same eye as the three previous ones.
    Selecting ``[2], [1], [0]`` from the previous tuple yields (1, 2, 3) ago.
    """
    index = 1 if side == "left" else 2
    return [frame[index], frame[4][2][index], frame[4][1][index], frame[4][0][index]]
