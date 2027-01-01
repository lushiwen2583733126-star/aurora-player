# SPDX-License-Identifier: GPL-3.0-or-later
"""Pack only known distributable files from a clean Build.cmd output (Python 3.10+)."""
import argparse
from pathlib import Path
import re
import zipfile

PORTABLE_FILES = (
    "Aurora.exe", "Aurora.exe.config", "LICENSE", "NOTICE.md", "README.md", "VALIDATION.md",
    "assets/Aurora.ico", "assets/motion.vpy", "assets/observe.lua", "assets/daily.lua", "assets/preview.lua",
    "assets/sky0.jpg", "assets/sky1.jpg", "assets/sky2.jpg",
    "assets/shaders/ArtCNN_C4F16.glsl", "assets/shaders/ArtCNN_C4F32.glsl",
    "assets/shaders/ArtCNN_C4F32_DN.glsl", "assets/shaders/ArtCNN_C4F32_DS.glsl",
    "assets/shaders/CfL_Prediction.glsl", "assets/shaders/Detail.glsl",
    "assets/shaders/FSRCNNX_x2_16-0-4-1.glsl", "assets/shaders/FSRCNNX_x2_8_0_4_1.glsl",
    "assets/shaders/SSimDownscaler.glsl",
    "docs/NETWORK.md", "docs/DailyControls.md", "docs/validation-0.4.2.json", "docs/validation-0.4.3.json", "docs/Aurora-0.4.3-home.jpg", "licenses/COPYING.GPLv3", "licenses/COPYING.LGPLv3",
    "licenses/art-LICENSE", "licenses/cfl-LICENSE", "licenses/mpv-Copyright",
    "tools/cat/bridge.py", "tools/cat/protocol_launcher.py",
)

def pack(build, dest, folder):
    if not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9._-]*', folder) or folder.endswith('.'):
        raise ValueError("folder must be a simple directory name")
    build = Path(build).resolve(strict=True)
    for rel in PORTABLE_FILES:
        p = build / rel
        if not p.is_file() or p.resolve(strict=True) != p:
            raise ValueError("missing or indirect release file: " + rel)
    # Fail rather than overwrite an existing release ZIP. No recursive directory upload.
    with zipfile.ZipFile(dest, 'x', compression=zipfile.ZIP_DEFLATED, compresslevel=7) as z:
        for rel in sorted(PORTABLE_FILES):
            z.write(build / rel, folder + "/" + rel)
    with zipfile.ZipFile(dest) as z:
        if z.testzip() is not None:
            raise ValueError("package integrity check failed")

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("build", help="clean build/Aurora directory")
    parser.add_argument("dest", help="path to a new ZIP")
    parser.add_argument("--folder", default="Aurora", help="top-level directory inside the ZIP")
    args = parser.parse_args()
    pack(args.build, args.dest, args.folder)
