# Third-party notices

This repository (vnavmesh, ffxiv-tc-port fork) includes material from the projects listed below.
Where a source has a license, its entry gives the exact commit the material was taken from and the
license text that applies to that material.

## Scope of this fork's own license

- The additions and modifications made by ffxiv-tc-port (relative to upstream commit
  `56401aef5e45ab3b8a4f20c5368d05ef33a4a451`) are licensed under AGPL-3.0-or-later. Full text:
  `AGPL-3.0.txt` in the repository root (https://github.com/ffxiv-tc-port/vnavmesh/blob/HEAD/AGPL-3.0.txt).
- That license does not cover the original upstream code or any material from the sources listed below,
  and it does not grant any rights to them.

## vnavmesh (upstream)

- Source: https://github.com/awgil/ffxiv_navmesh
- License: none declared. All rights in the original code remain with awgil and the upstream contributors.

## Other vnavmesh forks and visland

- https://github.com/AtmoOmen/ffxiv_navmesh-cn : per-territory navmesh customization data (coordinates).
- https://github.com/d12frosted/ffxiv_navmesh : path corridor and flight path straightening code.
- https://github.com/awgil/ffxiv_visland : the small localization helper was adapted from it.
- License: none declared by any of them. Rights remain with their respective authors. Files that contain
  this material say so in a comment.

## DotRecast

- Included as the git submodule `DotRecast`; zlib license, full text in `DotRecast/LICENSE.txt`.

## Navex

- Source: https://github.com/AtmoOmen/Navex
- Taken from commit: `9ecb712872e3a0f1a6ca5c982eda21a03aebc957` (2026-12-21). Only material from
  commit `37198566bb2c125697293066b349906404b1003c` or later (the BSD-3-Clause relicensing) is used.
- What was taken: per-territory navmesh customization data (off-mesh connection coordinates), and
  adapted source code (upward jump link generation; the "passed the waypoint" check used when following
  a path). Files that contain it say so in a header comment that points back to this notice.
- This project is not Navex, is not maintained or endorsed by the Navex author, and does not use
  the Navex name or any Navex icon or visual asset (those are excluded from the license below;
  see the upstream `TRADEMARK.md`).

```
Copyright (c) 2026 AtmoOmen (Navex).

Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.

3. neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products derived from this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```
