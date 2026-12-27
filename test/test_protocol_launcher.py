# SPDX-License-Identifier: GPL-3.0-or-later
"""On-demand launcher tests: no real network, player or Windows protocol change."""
import base64, io, pathlib, tempfile, unittest, sys, subprocess
sys.path.insert(0,str(pathlib.Path(__file__).resolve().parents[1]/'tools'/'cat'))
import protocol_launcher as p
def enc(s):return base64.b64encode(s.encode()).decode()
class LegacyProtocolTests(unittest.TestCase):
    def test_public(self):
        for raw in ('mpv://https://example.com/video.mp4','mpv://https//example.com/video.mp4',
            'mpv://play?u='+enc('https://example.com/video.mp4'),
            'mpv://dlss5?u='+enc('https://example.com/video.mp4')+'&a='+enc('https://example.com/audio.m4a')):
            self.assertEqual(p.checked(raw),(raw+'\n').encode())
    def test_reject(self):
        for raw in ('mpv://play?u='+enc('https://example.com/a?token=private'),
            'mpv://play?u='+enc('https://example.com/v')+'&c='+enc('sid=private'),
            'mpv://play?u='+enc('file:///private'),'mpv://play?u='+enc('https://user:pass@example.com/v'),
            'mpv://play?u='+enc('https://example.com/v')+'\n','mpv://evil?u='+enc('https://example.com/v')):
            with self.assertRaises(ValueError):p.checked(raw)
    def test_dispatch(self):
        with tempfile.TemporaryDirectory() as tmp:
            exe=pathlib.Path(tmp)/'Aurora.exe';exe.touch()
            class Sink(io.BytesIO):
                def close(self):pass
            class Process:
                stdin=Sink()
                def wait(self,timeout):return 0
            def spawn(argv,**kw):
                self.assertEqual(argv,[str(exe),'--cat-stdin'])
                self.assertFalse(kw['shell']);self.assertEqual(kw['stdin'],subprocess.PIPE)
                return Process()
            raw='mpv://play?u='+enc('https://example.com/movie.mp4')
            self.assertEqual(p.launch(raw,exe=exe,popen=spawn),0)
            self.assertEqual(Process.stdin.getvalue(),(raw+'\n').encode())
if __name__=='__main__':unittest.main()