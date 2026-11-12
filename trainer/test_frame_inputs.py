import unittest

from frame_inputs import jpeg_triplet


class JpegTripletTest(unittest.TestCase):
    def _frame(self):
        # Layout matches read_capture_file:
        # (labels, left_jpeg, right_jpeg, timestamp, previous frames)
        # Previous frames are oldest first: 3 ago, 2 ago, 1 ago.
        return (
            "labels",
            "L0",
            "R0",
            1000,
            [
                ("labels", "L3", "R3", 700, None),
                ("labels", "L2", "R2", 800, None),
                ("labels", "L1", "R1", 900, None),
            ],
        )

    def test_left_eye_uses_left_current_frame_and_left_history(self):
        self.assertEqual(
            jpeg_triplet(self._frame(), "left"),
            ["L0", "L1", "L2", "L3"],
        )

    def test_right_eye_uses_right_current_frame_and_right_history(self):
        # Regression: the right eye's current frame used to be the left eye's
        # LeftJpeg, which made training and inference disagree.
        self.assertEqual(
            jpeg_triplet(self._frame(), "right"),
            ["R0", "R1", "R2", "R3"],
        )


if __name__ == "__main__":
    unittest.main()
