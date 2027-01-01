# SPDX-License-Identifier: GPL-3.0-or-later
import runpy
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
TOOL = runpy.run_path(str(ROOT / "tools" / "package_portable.py"))
NEURAL_MODELS = ("FSRCNNX_x2_16-0-4-1.glsl", "FSRCNNX_x2_8_0_4_1.glsl")


class PortableShaderTests(unittest.TestCase):
    def test_quality_and_balanced_models_ship_in_portable_zip(self):
        with TemporaryDirectory() as temp:
            root = Path(temp) / "build"
            for name in TOOL["PORTABLE_FILES"]:
                item = root / name
                item.parent.mkdir(parents=True, exist_ok=True)
                item.write_bytes(b"fixture")
            for model in NEURAL_MODELS:
                source = ROOT / "assets" / "shaders" / model
                (root / "assets" / "shaders" / model).write_bytes(source.read_bytes())
            archive = Path(temp) / "public.zip"
            TOOL["pack"](root, archive, "Aurora")
            with ZipFile(archive) as packed:
                for model in NEURAL_MODELS:
                    member = "Aurora/assets/shaders/" + model
                    self.assertIn(member, packed.namelist(), model)
                    self.assertEqual(packed.read(member),
                                     (ROOT / "assets" / "shaders" / model).read_bytes())
