"""Unit tests for single-instance lock."""

from __future__ import annotations

import uuid
import unittest

from app.single_instance import SingleInstanceLock


class SingleInstanceLockTests(unittest.TestCase):
    def test_blocks_second_acquire_and_releases_cleanly(self) -> None:
        name = rf"Local\YaJarvisBridgePC.Test.{uuid.uuid4().hex}"
        first = SingleInstanceLock(name)
        second = SingleInstanceLock(name)
        try:
            self.assertTrue(first.acquire())
            self.assertTrue(first.acquired)
            self.assertFalse(second.acquire())
            self.assertFalse(second.acquired)
        finally:
            first.release()
        self.assertFalse(first.acquired)
        try:
            self.assertTrue(second.acquire())
        finally:
            second.release()


if __name__ == "__main__":
    unittest.main()
