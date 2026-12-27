# SPDX-License-Identifier: GPL-3.0-or-later
"""Run with: py -3 -B test/test_cat_bridge.py -v. Uses no installed player or browser."""
import contextlib
import http.client
import importlib.util
import json
from pathlib import Path
import os
import subprocess
import sys
from tempfile import TemporaryDirectory
import threading
import unittest
from unittest import mock
import zipfile

ROOT = Path(__file__).resolve().parents[1]
def module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod
bridge = module("cat_bridge", ROOT / "tools/cat/bridge.py")
packer = module("package_portable", ROOT / "tools/package_portable.py")

class BridgeTests(unittest.TestCase):
    def setUp(self):
        t = TemporaryDirectory()
        self.addCleanup(t.cleanup)
        self.root = Path(t.name).resolve()
    def file(self, name, content=b''):
        p = self.root / name
        p.parent.mkdir(exist_ok=True, parents=True)
        p.write_bytes(content)
        return p
    def test_package_before_source_build(self):
        exe = self.file("my renamed player/Aurora.exe")
        self.file("my renamed player/Build.cmd")
        built = self.file("my renamed player/build/Aurora/Aurora.exe")
        script = self.file("my renamed player/tools/cat/bridge.py")
        self.assertEqual(bridge.resolve_player(script), exe)
        exe.unlink()
        self.assertEqual(bridge.resolve_player(script), built)
    def test_explicit_selection_only(self):
        self.file("one/Aurora.exe")
        script = self.file("one/tools/cat/bridge.py")
        other = self.file("trusted player/Aurora.exe")
        self.assertEqual(bridge.resolve_player(script, str(other)), other)
        for wrong in [str(other.parent / 'absent' / 'Aurora.exe'), 'Aurora.exe', str(self.file('unexpected.exe'))]:
            with self.subTest(wrong=wrong), self.assertRaises(ValueError):
                bridge.resolve_player(script, wrong)
    def test_standalone(self):
        exe = self.file("separate/Aurora.exe")
        self.assertEqual(bridge.resolve_player(self.file("separate/bridge.py")), exe)
    def test_legacy_fallback_and_ambiguous_fail_closed(self):
        exe = self.file("Aurora-0.4.0-rc2-Local/Aurora.exe")
        script = self.file("猫抓隔离入口/bridge.py")
        self.assertEqual(bridge.resolve_player(script), exe)
        self.file("Aurora-0.4.0-rc1-Local/Aurora.exe")
        with self.assertRaisesRegex(ValueError, 'Multiple'):
            bridge.resolve_player(script)
        self.assertEqual(bridge.resolve_player(self.file("猫抓隔离入口/bridge-rc2.py")), exe)
    def test_missing_cli_failure_no_cwd_guess(self):
        exe = self.file("unrelated/Aurora.exe")
        script = self.file("my player/tools/cat/bridge.py", Path(bridge.__file__).read_bytes())
        cmd = [sys.executable, "-B", str(script), "--check-player"]
        result = subprocess.run(cmd, cwd=exe.parent, capture_output=True)
        self.assertEqual(result.returncode, 2)
        self.assertIn(b'--player', result.stderr)
        with_file = subprocess.run(cmd+["--player", str(exe)], cwd=self.root, capture_output=True)
        self.assertEqual(with_file.returncode, 0)
    def test_sdk_not_needed_for_path_check(self):
        self.file("release/Aurora.exe")
        script = self.file("release/tools/cat/bridge.py", Path(bridge.__file__).read_bytes())
        r = subprocess.run([sys.executable, "-I", "-S", str(script), "--check-player"], capture_output=True, env={**os.environ,"PYTHONIOENCODING":"utf-8"})
        self.assertEqual(r.returncode, 0)
        self.assertIn(b'Aurora.exe', r.stdout)
    def test_launch_passes_payload_to_stdin_not_args(self):
        exe = self.file('with spaces/Aurora.exe')
        data = b'mpv://play?u=dGVzdA==\n'
        sink = mock.MagicMock()
        child = mock.Mock(stdin=sink)
        with mock.patch.object(bridge.subprocess, 'Popen', return_value=child) as launch:
            self.assertIs(bridge.launch(exe, data), child)
        args, kw = launch.call_args
        self.assertEqual(args[0],[str(exe), '--cat-stdin'])
        self.assertEqual(kw['cwd'], exe.parent)
        self.assertEqual(kw['stdin'], subprocess.PIPE)
        self.assertFalse(kw.get('shell',False))
        self.assertNotIn('env', kw)
        sink.write.assert_called_once_with(data)
    @unittest.skipUnless(sys.platform == 'win32','Windows-only receiver')
    def test_real_listener_sends_default_template_without_cookie(self):
        self.assertIn('"c":""', (ROOT/'docs/NETWORK.md').read_text(encoding='utf8'))
        packets = []
        with bridge.listener(lambda pkt: packets.append(pkt) is None) as server:
            self.assertEqual(server.server_address[0],'127.0.0.1')
            t = threading.Thread(target=server.handle_request)
            t.start()
            with contextlib.closing(http.client.HTTPConnection("127.0.0.1",server.server_port,timeout=5)) as client:
                fields = {"u":bridge.encode("https://example.com/media.mp4"),"r":"","w":"","ua":"","c":""}
                body = json.dumps({"action":"catch","data":fields})
                client.request("POST","/play",body,{"Origin":bridge.ORIGIN,"X-Aurora":server.secret,"Content-Type":"application/json"})
                self.assertEqual(client.getresponse().status,202)
            t.join(5)
            self.assertFalse(t.is_alive())
            self.assertEqual(packets,[bridge.payload({"action":"catch","data":fields})])
            self.assertNotIn(b'c=',packets[0])
    @unittest.skipUnless(sys.platform == 'win32','Windows-only receiver')
    def test_split_capture_keeps_two_identities_and_refuses_bad_pair(self):
        # Two synthetic manual clicks with different origins and credentials.
        # No browser/real site/installed player is used.
        rows = [
            {"u":"https://example.invalid/capture/movie-30080.m4s?test=video",
             "r":"https://example.invalid/watch","w":"","ua":"AuroraTest","c":"fixture=video"},
            {"u":"https://audio.example.invalid/capture/movie-30280.m4s?test=audio",
             "r":"https://audio.example.invalid/watch","w":"","ua":"AuroraTest","c":"fixture=audio"}
        ]
        encoded = [{k:bridge.encode(v) for k,v in row.items()} for row in rows]
        posted=[]
        with bridge.listener(lambda pkt: posted.append(pkt) is None) as server:
            def post(obj, *, origin=bridge.ORIGIN, authenticated=True):
                body=json.dumps(obj)
                headers={"Origin":origin,"Content-Type":"application/json"}
                if authenticated:
                    headers["X-Aurora"]=server.secret
                t=threading.Thread(target=server.handle_request)
                t.start()
                try:
                    with contextlib.closing(http.client.HTTPConnection("127.0.0.1",server.server_port,timeout=5)) as c:
                        c.request("POST","/play",body,headers)
                        resp=c.getresponse()
                        self.assertEqual(resp.getheader("Cache-Control"),"no-store")
                        return resp.status
                finally:
                    t.join(5)
                    self.assertFalse(t.is_alive())
            video={"action":"catch","data":encoded[0]}
            audio={"action":"catch","data":encoded[1]}
            self.assertEqual(post(video,authenticated=False),403)
            self.assertEqual(post(audio,origin="https://example.invalid"),403)
            self.assertEqual(post(dict(video,audio=encoded[1])),403)
            self.assertEqual(posted,[])
            self.assertEqual(post(video),202)
            self.assertEqual(post(audio),202)
            self.assertEqual(len(posted),2)
            from urllib.parse import parse_qs
            for packet,expect in zip(posted, rows):
                self.assertTrue(packet.startswith(b"mpv://play?") and packet.endswith(b"\n"))
                query=parse_qs(packet.decode("ascii").strip().split("?",1)[1],strict_parsing=True)
                # Every capture preserves its own authorization. Never merge
                # cookies or referrers from the other independently sent track.
                self.assertEqual({k:bridge.decode(v[0]) for k,v in query.items()},
                                 {k:v for k,v in expect.items() if v})
            same=dict(encoded[0],u=bridge.encode("https://example.invalid/capture/movie-30280.m4s"))
            self.assertEqual(post(dict(video,audio=same)),202)
            self.assertIn(("a="+same['u']).encode("ascii"),posted[-1])
            wrong=dict(same,c=encoded[1]["c"])
            self.assertEqual(post(dict(video,audio=wrong)),403)
            self.assertEqual(len(posted),3)

    @unittest.skipUnless(sys.platform == 'win32','Windows launch path')
    def test_real_child_receives_only_fixed_argument_and_stdin(self):
        compiler = Path(os.environ['SystemRoot'])/'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        if not compiler.is_file():
            self.skipTest('C# compiler unavailable')
        # A local fixture with the expected EXE name, not the player. It signals via exit code only.
        code = self.file('fixture.cs', b'''using System; class Fixture {
            static int Main(string[] args) {
                return args.Length == 1 && args[0] == "--cat-stdin" &&
                       Console.In.ReadToEnd() == "synthetic-stdin-check\\n" ? 0 : 7;
            }
        }''')
        exe = self.root/'artificial player'/'Aurora.exe'
        exe.parent.mkdir()
        subprocess.run([str(compiler),'/nologo','/target:exe','/out:'+str(exe),str(code)], check=True,capture_output=True)
        script = self.file('artificial player/tools/cat/bridge.py')
        child=bridge.launch(bridge.resolve_player(script),b'synthetic-stdin-check\n')
        self.assertEqual(child.wait(8),0)

    def test_pack_and_run_entry_from_renamed_clean_extraction(self):
        build = self.root / 'build'
        for rel in packer.PORTABLE_FILES:
            self.file('build/'+rel, Path(bridge.__file__).read_bytes() if rel=='tools/cat/bridge.py' else b'fixture')
        for private in ['Tests.exe','runtime/private.dll','data/settings.json','tools/cat/extra.py','assets/local.jpg']:
            self.file('build/'+private)
        dest = self.root/'new.zip'
        packer.pack(build,dest,'Renamed-Player')
        with zipfile.ZipFile(dest) as z:
            self.assertEqual(set(z.namelist()),{'Renamed-Player/'+x for x in packer.PORTABLE_FILES})
            z.extractall(self.root/'use')
        extracted=self.root/'use'/'Renamed-Player'
        result=subprocess.run([sys.executable,'-X','utf8','-B',str(extracted/'tools/cat/bridge.py'),'--check-player'],cwd=self.root,capture_output=True)
        self.assertEqual(result.returncode,0)
        self.assertEqual(Path(result.stdout.decode('utf8').strip()),extracted/'Aurora.exe')
        with self.assertRaises(FileExistsError):
            packer.pack(build,dest,'Again')
        (build/'tools/cat/bridge.py').unlink()
        with self.assertRaisesRegex(ValueError,'bridge.py'):
            packer.pack(build,self.root/'other.zip','Other')

if __name__ == "__main__":
    unittest.main()
