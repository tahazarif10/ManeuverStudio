"""Windows GPU transport for the isolated observer OpenGL context."""

import ctypes as ct
from ctypes import wintypes as win


class GpuTransportError(RuntimeError):
    pass


Pointer = ct.c_void_p
UInt = win.UINT
Result = win.LONG


def com(obj, index, result, *args):
    vtable = ct.cast(obj, ct.POINTER(ct.POINTER(Pointer))).contents
    return ct.WINFUNCTYPE(result, Pointer, *args)(vtable[index])


def release(obj):
    if obj:
        com(obj, 2, UInt)(obj)


def check(result, operation):
    if result < 0:
        raise GpuTransportError(f"{operation}: 0x{result & 0xffffffff:08x}")


class Presentation(ct.Structure):
    _fields_ = [(name, UInt) for name in (
        "width", "height", "format", "count", "multisample", "quality", "swap"
    )] + [("window", win.HWND), ("windowed", win.BOOL), ("auto_depth", win.BOOL)] + [
        (name, UInt) for name in ("depth_format", "flags", "refresh", "interval")
    ]


def device():
    api, result = Pointer(), Pointer()
    check(ct.WinDLL("d3d9").Direct3DCreate9Ex(32, ct.byref(api)), "Direct3DCreate9Ex")
    try:
        desktop = ct.WinDLL("user32").GetDesktopWindow
        desktop.restype = win.HWND
        window = desktop()
        present = Presentation(1, 1, 22, 1, 0, 0, 1, window, True)
        create = com(api, 20, Result, UInt, UInt, win.HWND, UInt,
                     ct.POINTER(Presentation), Pointer, ct.POINTER(Pointer))
        # Hardware device, software vertex processing (the device only blits).
        check(create(api, 0, 1, window, 0x26, ct.byref(present), None, ct.byref(result)), "CreateDeviceEx")
        return result
    finally:
        release(api)


class SharedSurfaces:
    """Three DX9Ex render targets. WGL unlock makes each finished blit visible to D3D."""

    def __init__(self, renderer):
        from OpenGL import GL
        self.gl = GL
        self.renderer = renderer
        renderer._gl_context.make_current()
        address = ct.WinDLL("opengl32").wglGetProcAddress
        address.restype = Pointer

        def proc(name, result, *args):
            ptr = address(name.encode("ascii"))
            if not ptr or ptr <= 3 or ptr == Pointer(-1).value:
                raise GpuTransportError(f"OpenGL driver lacks {name}")
            return ct.WINFUNCTYPE(result, *args, use_last_error=True)(ptr)

        self.open = proc("wglDXOpenDeviceNV", Pointer, Pointer)
        self.close_device = proc("wglDXCloseDeviceNV", win.BOOL, Pointer)
        self.share = proc("wglDXSetResourceShareHandleNV", win.BOOL, Pointer, Pointer)
        self.register = proc("wglDXRegisterObjectNV", Pointer, Pointer, Pointer, UInt, UInt, UInt)
        self.unregister = proc("wglDXUnregisterObjectNV", win.BOOL, Pointer, Pointer)
        self.lock = proc("wglDXLockObjectsNV", win.BOOL, Pointer, ct.c_int, ct.POINTER(Pointer))
        self.unlock = proc("wglDXUnlockObjectsNV", win.BOOL, Pointer, ct.c_int, ct.POINTER(Pointer))
        self.device = device()
        self.slots = {}
        self.interop = self.open(self.device)
        if not self.interop:
            release(self.device)
            raise GpuTransportError(f"WGL could not open the Direct3D device ({ct.get_last_error()})")

    def get_slot(self, slot):
        if slot in self.slots:
            return self.slots[slot]
        gl = self.gl
        texture, handle = Pointer(), Pointer()
        create = com(self.device, 23, Result, UInt, UInt, UInt, UInt, UInt, UInt,
                     ct.POINTER(Pointer), ct.POINTER(Pointer))
        check(create(self.device, self.renderer.width, self.renderer.height, 1, 1, 22, 0,
                     ct.byref(texture), ct.byref(handle)), "CreateTexture")
        name, fbo, registration = 0, 0, None
        try:
            if not self.share(texture, handle):
                raise GpuTransportError(f"WGL failed to share texture ({ct.get_last_error()})")
            name = int(gl.glGenTextures(1))
            registration = self.register(self.interop, texture, name, gl.GL_TEXTURE_2D, 2)
            if not registration:
                raise GpuTransportError(f"WGL failed to register texture ({ct.get_last_error()})")
            fbo = int(gl.glGenFramebuffers(1))
            item = texture, handle.value, name, fbo, Pointer(registration)
            self.slots[slot] = item
            return item
        except BaseException:
            if registration:
                self.unregister(self.interop, registration)
            if name:
                gl.glDeleteTextures([name])
            release(texture)
            raise

    def publish(self, slot):
        gl = self.gl
        renderer = self.renderer
        _, handle, name, fbo, registration = self.get_slot(slot)
        if not self.lock(self.interop, 1, ct.byref(registration)):
            raise GpuTransportError(f"WGL surface lock failed ({ct.get_last_error()})")
        try:
            context = renderer._mjr_context
            gl.glBindFramebuffer(gl.GL_READ_FRAMEBUFFER, context.offFBO)
            gl.glBindFramebuffer(gl.GL_DRAW_FRAMEBUFFER, fbo)
            gl.glFramebufferTexture2D(gl.GL_DRAW_FRAMEBUFFER, gl.GL_COLOR_ATTACHMENT0, gl.GL_TEXTURE_2D, name, 0)
            if gl.glCheckFramebufferStatus(gl.GL_DRAW_FRAMEBUFFER) != gl.GL_FRAMEBUFFER_COMPLETE:
                raise GpuTransportError("Shared OpenGL framebuffer is incomplete")
            width, height = renderer.width, renderer.height
            gl.glBlitFramebuffer(0, 0, width, height, 0, height, width, 0, gl.GL_COLOR_BUFFER_BIT, gl.GL_NEAREST)
        finally:
            gl.glBindFramebuffer(gl.GL_FRAMEBUFFER, renderer._mjr_context.offFBO)
            if not self.unlock(self.interop, 1, ct.byref(registration)):
                raise GpuTransportError(f"WGL surface unlock failed ({ct.get_last_error()})")
        return handle

    def close(self):
        self.renderer._gl_context.make_current()
        for texture, _, name, fbo, registration in self.slots.values():
            self.gl.glDeleteFramebuffers(1, [fbo])
            self.unregister(self.interop, registration)
            self.gl.glDeleteTextures([name])
            release(texture)
        self.slots.clear()
        self.close_device(self.interop)
        release(self.device)
