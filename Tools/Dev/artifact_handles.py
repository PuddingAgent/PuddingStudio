"""Pin inspected Windows objects. Never recursively remove a path by name."""
from contextlib import ExitStack
import ctypes as c
from ctypes import wintypes as w

from worktree import Unsafe


kernel = c.WinDLL("kernel32", use_last_error=True)
open_file = kernel.CreateFileW
open_file.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, w.LPVOID, w.DWORD, w.DWORD, w.HANDLE]
open_file.restype = w.HANDLE
close = kernel.CloseHandle
close.argtypes = [w.HANDLE]
set_info = kernel.SetFileInformationByHandle
set_info.argtypes = [w.HANDLE, c.c_int, w.LPVOID, w.DWORD]
DELETE = 0x10000
GENERIC_READ = 0x80000000
OPEN_EXISTING = 3
OPEN_REPARSE_POINT = 0x00200000
BACKUP_SEMANTICS = 0x02000000
FILE_DISPOSITION_INFO = 4


def hold(stack, path, folder=False, parent_only=False):
    access = 0 if parent_only else DELETE | (0 if folder else GENERIC_READ)
    share = 3 if folder or parent_only else 0  # directories allow read/write but never rename
    handle = open_file(str(path), access, share, None, OPEN_EXISTING,
                       OPEN_REPARSE_POINT | BACKUP_SEMANTICS, None)
    if handle == w.HANDLE(-1).value:
        raise Unsafe(f"locked-or-inaccessible ({c.get_last_error()})")
    # Close each marked child before asking Windows to remove its parent.
    cleanup = stack.enter_context(ExitStack())
    cleanup.callback(close, handle)
    return handle, cleanup


def dispose(held):
    handle, cleanup = held
    flag = w.BOOL(True)
    if not set_info(handle, FILE_DISPOSITION_INFO, c.byref(flag), c.sizeof(flag)):
        raise c.WinError(c.get_last_error())
    cleanup.close()
