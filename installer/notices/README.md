# Supplemental third-party notices

These notices supplement the licenses that already ship with the Python archive, wheels, and .NET runtime packs. They cover the exact Windows x64 inputs identified below. Setup and the offline packaging step do not fetch these files.

## Provenance

| Included material | Verified upstream source |
| --- | --- |
| Python 3.14.10 embeddable x64 dependency versions | [CPython archive release and checksum](https://www.python.org/downloads/release/python-31410/), [archive SPDX inventory](https://www.python.org/ftp/python/3.14.10/python-3.14.10-embed-amd64.zip.spdx.json), and [Windows dependency selections](https://raw.githubusercontent.com/python/cpython/v3.14.10/PCbuild/get_externals.bat) |
| OpenSSL 3.5.9 license and acknowledgements | [License](https://raw.githubusercontent.com/openssl/openssl/openssl-3.5.9/LICENSE.txt) and [pinned CPython source archive](https://codeload.github.com/python/cpython-source-deps/tar.gz/refs/tags/openssl-3.5.9), root `LICENSE.txt` and `ACKNOWLEDGEMENTS.md` |
| Expat 2.9.0 | [Expat source archive](https://github.com/libexpat/libexpat/releases/download/R_2_9_0/expat-2.9.0.tar.gz), `expat-2.9.0/COPYING`. The archive SHA-256 matches the CPython SPDX entry. |
| mpdecimal 4.0.0 | [Pinned CPython source archive](https://codeload.github.com/python/cpython-source-deps/tar.gz/refs/tags/mpdecimal-4.0.0), root `COPYRIGHT.txt`. The Windows build specifies 4.0.0 and the embedded decimal extension identifies that version. |
| XZ Utils 5.2.5 and zlib-ng 2.2.4 | [XZ Utils COPYING](https://raw.githubusercontent.com/python/cpython-source-deps/xz-5.2.5/COPYING) documents the public-domain liblzma code. [zlib-ng license](https://raw.githubusercontent.com/zlib-ng/zlib-ng/2.2.4/LICENSE.md) records the zlib terms. |
| GLFW 3.4 from pyGLFW 2.11.1 | [Native GLFW license](https://raw.githubusercontent.com/glfw/glfw/3.4/LICENSE.md). The MIT pyGLFW notice continues to ship from its wheel. |
| WPF 10.0.10 | [Versioned WPF third-party notice](https://raw.githubusercontent.com/dotnet/wpf/v10.0.10/THIRD-PARTY-NOTICES.TXT). The installed .NET runtime-pack notices remain in their own directories. |
| HarfBuzz 14.2.1 from OpenCV 5.1.0.95 | [Project COPYING](https://raw.githubusercontent.com/harfbuzz/harfbuzz/14.2.1/COPYING) and [Microsoft USE table terms](https://raw.githubusercontent.com/harfbuzz/harfbuzz/14.2.1/src/ms-use/COPYING). The Windows wheel checksum matches the [PyPI release](https://pypi.org/project/opencv-python-headless/5.1.0.95/) and its embedded build information identifies HarfBuzz 14.2.1. |
| Intel IPP ICV and wrappers 2026.1.0 from OpenCV 5.1.0.95 | `EULA.rtf` and `third-party-programs.txt` from the exact [Windows Intel archive](https://raw.githubusercontent.com/opencv/opencv_3rdparty/4fe81acdb1688d5f2a3fa6f34b1c28793e706f0b/ippicv/ippicv_2026.1.0_win_intel64_20260922_general.zip), selected by [OpenCV 5.1.0](https://raw.githubusercontent.com/opencv/opencv/5.1.0/3rdparty/ippicv/ippicv.cmake). Its MD5 matches OpenCV's published archive selector (`d24183f73b413c5b4e2d2b371affc82a`). The wheel's original, older IPP notice is preserved as upstream supplied it. |

The existing CPython archive already includes bzip2, libffi, and Zstandard texts. SQLite 3.50.4 is [public domain](https://www.sqlite.org/copyright.html). No replacements are required for those texts.

## LibTomMath in CPython 3.14.10

CPython [pins Tcl/Tk 9.0.4.0](https://github.com/python/cpython/blob/v3.14.10/PCbuild/get_externals.bat).
The embedded `libtommath.dll` (SHA-256 `b1834c6e5a2789cff054bafe96d6c96db18b3a9d72c4df88711ef9c7c8bc45d9`)
matches the [AMD64 dependency](https://github.com/python/cpython-bin-deps/blob/tcltk-9.0.4.0/amd64/bin/libtommath.dll)
after excluding the signing certificate and normalizing the PE checksum and certificate directory.
The resulting 81,408 bytes have SHA-256 `2d760fefb452665b6af8c8d9d29f3a8378f10fc0847cdd9938ea0cb5edf1d573`.
The [matching header](https://github.com/python/cpython-bin-deps/blob/tcltk-9.0.4.0/amd64/include/tommath.h)
credits Tom St Denis and identifies the Unlicense. The [upstream license text](https://github.com/libtom/libtommath/blob/76f6321cda7a22f344aaa9d58977965f75f2de5f/LICENSE)
is included in [libtommath-UNLICENSE.txt](python-3.14.10/libtommath-UNLICENSE.txt).

## OpenCV distribution

For Intel IPP 2026.1.0 see the [Intel Simplified Software License](opencv-5.1.0.95/ipp-2026.1.0/EULA.rtf)
and [third-party declaration](opencv-5.1.0.95/ipp-2026.1.0/third-party-programs.txt).
The offline installer excludes the separate Windows OpenCV FFmpeg plugins.
The update packages for OpenCV 4.12 and 5.1 include those plugins. Both
delivery paths include PyAV 19.1.0 for the controller and simulator encoder.

## Additional runtime notices

- AvalonEdit 6.3.1.120 uses the [MIT license](runtime/AvalonEdit-LICENSE.txt).
- The Python 3.13.17 and 3.14.10 Windows packages contain byte-identical
  libssl-3.dll and libcrypto-3.dll. The OpenSSL 3.5.9 license and acknowledgements
  under python-3.14.10 cover those copies. Each interpreter also includes
  the libffi notice in its own LICENSE.txt.
- Pillow 13.0.0 includes component notices in its dist-info licenses directory
  for FreeType, HarfBuzz, Brotli, Little CMS, libavif, libjpeg-turbo, libpng,
  WebP, OpenJPEG, TIFF, XZ and zlib-ng.
- [Supplemental texts and origins](runtime/SOURCES.txt) include the GCC
  runtime exception and multimedia library notices. They supplement the
  original package licenses. Upstream reference texts alone do not establish
  the exact build configuration, license choice or corresponding source.
  In particular, confirm the combined terms for FFmpeg, x264 and x265
  before redistributing either runtime.

## Open distribution questions

- Microsoft redistribution rights, applicable runtime terms, and downstream assent still require review. Including an upstream file does not establish those rights.
- The precise corresponding-source and GCC runtime obligations for NumPy's OpenBLAS binary remain open.
- Review downstream terms for compatibility with Intel's redistribution conditions before external distribution.

## Source publication

The project uses the [PolyForm Shield License 1.0.0](../../LICENSE.md). Branding rights are documented separately in [NOTICE.md](../../NOTICE.md).

See [the source release notices](../../THIRD_PARTY_NOTICES.md) for marker tables and [the catalog photo credits](../../studio/Assets/RobotCatalog/PHOTO-SOURCES.md) for the adapted Raspberry Pi photograph. Source setup downloads dependencies. The unresolved binary redistribution questions above concern distribution of bundled runtimes or executables.
