import json, tempfile, unittest
from pathlib import Path
from unittest.mock import patch
import engine_profiles as ep

class TestLocalProfiles(unittest.TestCase):
    def test_standard_isolated_config(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp); exe=root/"source"/"mpv.exe";exe.parent.mkdir();exe.touch()
            with patch.object(ep,"RUNTIME",root/"runtime"):
                r=ep.standalone(exe)["standard"]
                self.assertEqual(Path(r["exe"]),exe.resolve())
                self.assertTrue((Path(r["config"])/"mpv.conf").is_file())
                self.assertFalse(r["enhancements"])
                self.assertFalse((exe.parent/"portable_config").exists())
    def test_dual_copy_excludes_history_and_never_overwrites(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp);src=root/"source"
            for name in ("mpv.lite","mpv-dlss5"):
                d=src/name;cfg=d/"portable_config";(cfg/"scripts").mkdir(parents=True)
                (d/"mpv.exe").write_bytes(b"fixture")
                (cfg/"mpv.conf").write_text("idle=yes\n")
                (cfg/"scripts"/"switch.lua").write_text("-- old switch")
                (cfg/"danmaku-history.json").write_text("{}")
                (cfg/"cookies.txt").write_text("fixture secret")
                (cfg/".git").mkdir();(cfg/".git"/"config").write_text("fixture")
            (src/"mpv-dlss5"/"ReShade.ini").write_text("IntermediateCachePath=original\nNeuralUplift=1\n")
            with patch.object(ep,"RUNTIME",root/"runtime"):
                r=ep.clone_dual(src)
                for kind,e in r.items():
                    cfg=Path(e["config"])
                    self.assertTrue((cfg/"scripts/aurora_bridge.lua").is_file())
                    for n in ("scripts/switch.lua","danmaku-history.json","cookies.txt",".git"):
                        self.assertFalse((cfg/n).exists())
                    self.assertTrue(Path(e["exe"]).is_file())
                copied=Path(r["dlss"]["exe"]).parent/"ReShade.ini"
                self.assertIn(str(root/"runtime"/"dual"/"mpv-dlss5"/"aurora-cache"),copied.read_text())
                self.assertTrue(ep.read_neural(r["dlss"]))
                self.assertIn("IntermediateCachePath=original",(src/"mpv-dlss5"/"ReShade.ini").read_text())
                with self.assertRaises(FileExistsError):ep.clone_dual(src)

if __name__=="__main__":unittest.main()
