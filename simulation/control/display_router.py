"""Session-local HighGUI display bridge. The simulator never consumes these pixels."""

from contextlib import contextmanager
import mmap
import math
import os
import struct
import time

import cv2
import numpy as np


MAP_ENV = "MANEUVER_STUDIO_CONTROLLER_DISPLAY"
CONTROL = 144  # published slot, reader slot, key write/read counters, 32 keys
HEADER = 16
SLOT = HEADER + 3840 * 2160 * 3


class ControllerDisplay:
    def __init__(self, shared):
        self.shared = shared
        self.primary = None
        self.sequence = 0
        self.native_only = False
        self.native = set()
        self.pending = {}
        self.original = {}
        self.events = None
        self.hidden = None

    def attach_events(self, name):
        import _winapi
        from subprocess import Handle

        self.win = _winapi
        self.events = (
            Handle(_winapi.OpenEventW(0x100000, False, name + "-stop")),
            Handle(_winapi.OpenEventW(0x100002, False, name + "-key")),
        )

    def mark_native(self, name):
        first = not self.native
        self.native.add(name)
        if first and self.events:
            self.win.SetEvent(self.events[1])

    def read(self, offset):
        return struct.unpack_from("<i", self.shared, offset)[0]

    def write(self, offset, value):
        struct.pack_into("<i", self.shared, offset, value)

    def publish(self, image):
        if not isinstance(image, np.ndarray) or image.ndim not in (2, 3):
            return False
        height, width = image.shape[:2]
        channels = 1 if image.ndim == 2 else image.shape[2]
        if not width or not height or channels not in (1, 3, 4) or width * height * 3 > SLOT - HEADER:
            return False
        if image.dtype != np.uint8:
            return False
        published, pinned = struct.unpack_from("<2i", self.shared)
        slot = next(i for i in range(1, 4) if i not in (published, pinned))
        start = CONTROL + (slot - 1) * SLOT
        self.sequence += 1
        offset = start + HEADER
        if channels == 4:
            channels = 3
            pixels = np.ndarray((height, width, channels), np.uint8, self.shared, offset)
            cv2.cvtColor(image, cv2.COLOR_BGRA2BGR, dst=pixels)
        elif image.flags.c_contiguous:
            self.shared[offset:offset + image.nbytes] = memoryview(image).cast("B")
        else:
            pixels = np.ndarray(image.shape, np.uint8, self.shared, offset)
            np.copyto(pixels, image)
        struct.pack_into("<4i", self.shared, start, self.sequence, width, height, channels)
        self.write(0, slot)
        return True

    def hide(self):
        self.write(0, 0)
        self.write(12, self.read(8))
        if self.hidden is not None:
            self.win.SetEvent(self.hidden)
            self.hidden = None

    def named_window(self, winname, flags=cv2.WINDOW_AUTOSIZE):
        if (isinstance(winname, str) and winname and flags == cv2.WINDOW_AUTOSIZE
                and not self.native_only and winname not in self.native):
            if self.primary is None:
                self.pending[winname] = flags
                return
            if winname == self.primary and self.read(0):
                return
        if winname == self.primary and self.read(0):
            self.promote(winname, flags)
            return
        result = self.original["namedWindow"](winname, flags)
        self.pending.pop(winname, None)
        self.mark_native(winname)
        return result

    def open_pending(self, name):
        if name in self.pending:
            self.original["namedWindow"](name, self.pending[name])
            del self.pending[name]
            self.mark_native(name)

    def promote(self, name, flags=cv2.WINDOW_AUTOSIZE):
        if name != self.primary or not self.read(0):
            return
        slot = self.read(0)
        start = CONTROL + (slot - 1) * SLOT
        _, width, height, channels = struct.unpack_from("<4i", self.shared, start)
        frame = np.frombuffer(self.shared[start + HEADER:start + HEADER + width * height * channels],
                              dtype=np.uint8).reshape(height, width, channels)
        self.original["namedWindow"](name, flags)
        self.original["imshow"](name, frame)
        self.mark_native(name)
        self.hide()

    def imshow(self, winname, mat):
        if not isinstance(winname, str) or not winname:
            return self.original["imshow"](winname, mat)
        if self.primary is None:
            self.primary = winname
            self.pending.pop(winname, None)
            for name in tuple(self.pending):
                self.open_pending(name)
        if not self.native_only and winname == self.primary and winname not in self.native:
            if self.publish(mat):
                return
            self.promote(winname)
        result = self.original["imshow"](winname, mat)
        self.mark_native(winname)
        return result

    def destroy_window(self, winname):
        if winname in self.pending:
            del self.pending[winname]
            return
        if winname == self.primary and self.read(0):
            self.hide()
            self.primary = None
            return
        result = self.original["destroyWindow"](winname)
        self.native.discard(winname)
        if winname == self.primary:
            self.primary = None
        return result

    def destroy_all(self):
        try:
            self.original["destroyAllWindows"]()
        finally:
            self.native.clear()
            self.pending.clear()
            self.primary = None
            self.native_only = False
            self.hide()

    def key(self):
        tail, head = self.read(12), self.read(8)
        if head == tail:
            return -1
        key = self.read(16 + tail % 32 * 4)
        self.write(12, tail + 1)
        if self.events and tail + 1 != head:
            self.win.SetEvent(self.events[1])
        return key

    def wait(self, name, delay=0):
        for pending in tuple(self.pending):
            self.open_pending(pending)
        native = self.original[name]
        if not self.read(0):
            return native() if name == "pollKey" else native(delay)
        deadline = time.monotonic() + delay / 1000
        handles = None
        if self.events and name != "pollKey":
            from subprocess import Handle
            if self.hidden is None:
                self.hidden = Handle(self.win.CreateEventW(0, True, False, None))
            handles = (self.events[0], self.hidden, self.events[1])
            if not self.read(0):
                return -1
        while True:
            key = self.key()
            if key >= 0:
                return key if name == "waitKeyEx" else key & 255
            if self.native:
                key = native() if name == "pollKey" else native(1)
                if key >= 0:
                    return key
            if name == "pollKey" or delay > 0 and time.monotonic() >= deadline:
                return -1
            if handles:
                timeout = max(0, math.ceil((deadline - time.monotonic()) * 1000)) if delay > 0 else self.win.INFINITE
                if self.native:
                    timeout = min(timeout, 5)
                result = self.win.WaitForMultipleObjects(handles, False, timeout)
                if result < 2:
                    return -1
            else:
                time.sleep(.005)

    def native_operation(self, operation, window_index):
        native = getattr(cv2, operation)

        def invoke(*args, **kwargs):
            if window_index is None:
                for pending in tuple(self.pending):
                    self.open_pending(pending)
                self.promote(self.primary)
                self.native_only = True
            else:
                name = (args[window_index] if len(args) > window_index else
                        kwargs.get("winname", kwargs.get("windowName")))
                if isinstance(name, str):
                    self.open_pending(name)
                if isinstance(name, str) and name == self.primary:
                    self.promote(name)
            return native(*args, **kwargs)
        return invoke

    def install(self):
        hooks = {
            "namedWindow": self.named_window, "imshow": self.imshow,
            "destroyWindow": self.destroy_window, "destroyAllWindows": self.destroy_all,
            "waitKey": lambda delay=0: self.wait("waitKey", delay),
            "waitKeyEx": lambda delay=0: self.wait("waitKeyEx", delay),
            "pollKey": lambda: self.wait("pollKey"),
        }
        # Native HighGUI owns specialized interaction, including mouse callbacks and trackbars.
        for operation, index in (
            ("setMouseCallback", 0), ("createTrackbar", 1),
            ("resizeWindow", 0), ("moveWindow", 0), ("setWindowProperty", 0),
            ("setWindowTitle", 0), ("getWindowProperty", 0), ("getWindowImageRect", 0),
            ("getTrackbarPos", 1), ("setTrackbarPos", 1),
            ("setTrackbarMin", 1), ("setTrackbarMax", 1),
            ("displayOverlay", 0), ("displayStatusBar", 0),
            ("saveWindowParameters", 0), ("loadWindowParameters", 0),
            ("selectROI", 0), ("selectROIs", 0), ("startWindowThread", None),
            ("createButton", None), ("setOpenGlDrawCallback", 0),
            ("setOpenGlContext", 0), ("updateWindow", 0),
        ):
            if hasattr(cv2, operation):
                hooks[operation] = self.native_operation(operation, index)
        for name, hook in hooks.items():
            self.original[name] = getattr(cv2, name)
            setattr(cv2, name, hook)

    def close(self):
        try:
            self.destroy_all()
        except cv2.error:
            self.hide()
        finally:
            for name, function in self.original.items():
                setattr(cv2, name, function)
            self.events = None


@contextmanager
def route_controller_display():
    name = os.environ.get(MAP_ENV)
    if not name:
        yield
        return
    with mmap.mmap(-1, CONTROL + 3 * SLOT, tagname=name) as shared:
        display = ControllerDisplay(shared)
        display.attach_events(name)
        display.install()
        try:
            yield
        finally:
            display.close()
