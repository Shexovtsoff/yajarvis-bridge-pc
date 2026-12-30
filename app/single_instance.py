"""Single-instance guard (Win32 named mutex on Windows, flock on POSIX)."""

from __future__ import annotations

import ctypes
import os
from pathlib import Path
import tempfile

MUTEX_NAME = r"Local\YaJarvisBridgePC.SingleInstance"
_ERROR_ALREADY_EXISTS = 183


class SingleInstanceLock:
    """Kernel-managed lock that auto-releases when the process exits or crashes."""

    def __init__(self, name: str = MUTEX_NAME) -> None:
        self._name = name
        self._handle: int | None = None
        self._fd: int | None = None
        self._acquired = False

    @property
    def acquired(self) -> bool:
        return self._acquired

    def acquire(self) -> bool:
        if self._acquired:
            return True
        if os.name == "nt":
            kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
            kernel32.CreateMutexW.argtypes = [ctypes.c_void_p, ctypes.c_bool, ctypes.c_wchar_p]
            kernel32.CreateMutexW.restype = ctypes.c_void_p
            kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
            kernel32.CloseHandle.restype = ctypes.c_bool

            handle = kernel32.CreateMutexW(None, False, self._name)
            if not handle:
                # Fail open only if Win32 mutex creation itself fails unexpectedly
                return True
            if ctypes.get_last_error() == _ERROR_ALREADY_EXISTS:
                kernel32.CloseHandle(handle)
                self._acquired = False
                return False
            self._handle = int(handle)
            self._acquired = True
            return True

        import fcntl

        safe = self._name.replace("\\", "_").replace("/", "_")
        lock_path = Path(tempfile.gettempdir()) / f"{safe}.lock"
        fd = os.open(str(lock_path), os.O_CREAT | os.O_RDWR, 0o600)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            os.close(fd)
            self._acquired = False
            return False
        self._fd = fd
        self._acquired = True
        return True

    def release(self) -> None:
        if not self._acquired:
            return
        if os.name == "nt":
            if self._handle is not None:
                kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
                kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
                kernel32.CloseHandle.restype = ctypes.c_bool
                kernel32.CloseHandle(self._handle)
                self._handle = None
        else:
            if self._fd is not None:
                try:
                    import fcntl

                    fcntl.flock(self._fd, fcntl.LOCK_UN)
                finally:
                    os.close(self._fd)
                    self._fd = None
        self._acquired = False

    def __enter__(self) -> "SingleInstanceLock":
        self.acquire()
        return self

    def __exit__(self, *_exc: object) -> None:
        self.release()
