# SPDX-License-Identifier: GPL-3.0-or-later
"""Cat Catch 2.7.4 manual POST -> local Aurora player. Python 3.10+, Windows."""
import argparse, base64, json, hmac, re, secrets, socket, subprocess, threading
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from urllib.parse import urlsplit
ORIGIN='chrome-extension://jfedfbgedapdagkghmgibemcoggfppbb'
def decode(s):
    if not isinstance(s,str): raise ValueError()
    v=base64.b64decode(s,validate=True).decode('utf8')
    if any(ord(c)<32 or ord(c)==127 for c in v): raise ValueError()
    return v
def encode(s):
    return base64.b64encode(s.encode()).decode()
def media(row):
    if not isinstance(row,dict) or set(row)!={'u','r','w','ua','c'}:raise ValueError()
    fields={k:decode(v) for k,v in row.items()}
    for k in ('u','r','w'):
        s=fields[k]
        if not s and k!='u':continue
        p=urlsplit(s)
        if (not p.hostname or p.username!=None or p.scheme not in ('http','https') or
            len(s)>16384 or '\\' in s or any(x.isspace() for x in s) or
            p.hostname in ('localhost','127.0.0.1','::1') or p.port==0):raise ValueError()
    if fields['c'] and urlsplit(fields['u']).scheme!='https':raise ValueError()
    for k,n in [('ua',1024),('c',8192)]:
        if not fields[k].isascii() or len(fields[k])>n:raise ValueError()
    return fields
def payload(obj):
    if not isinstance(obj,dict) or obj.get('action')!='catch' or set(obj)-{'action','data','audio'}:raise ValueError()
    v=media(obj['data'])
    if 'audio' in obj:
        a=media(obj['audio'])
        if a['u']==v['u'] or urlsplit(a['u'])[:2]!=urlsplit(v['u'])[:2] or any(a[k]!=v[k] for k in ('r','w','ua','c')):raise ValueError()
        v['a']=a['u']
    data=('mpv://play?'+'&'.join(k+'='+encode(s) for k,s in v.items() if s)+'\n').encode()
    if len(data)>65536:raise ValueError()
    return data
class Receiver(HTTPServer):
    allow_reuse_address=False
    def server_bind(self):
        self.socket.setsockopt(socket.SOL_SOCKET,socket.SO_EXCLUSIVEADDRUSE,1)
        super().server_bind()
    def get_request(self):
        sock,addr=super().get_request()
        sock.settimeout(3)
        return sock,addr
    def handle_error(self,*args):pass # never log untrusted request data
class Post(BaseHTTPRequestHandler):
    def log_message(self,*args):pass
    def one(self,k):
        vals=self.headers.get_all(k,[])
        if len(vals)!=1:raise ValueError()
        return vals[0]
    def do_POST(self):
        try:
            s=self.server
            if (self.path!='/play' or self.one('Host')!='127.0.0.1:'+str(s.server_port) or
                self.one('Origin')!=ORIGIN or 'Transfer-Encoding' in self.headers or
                self.one('Content-Type').split(';')[0].strip()!='application/json' or
                not hmac.compare_digest(self.one('X-Aurora'),s.secret)):
                raise ValueError()
            size=int(self.one('Content-Length'))
            if not 0<size<=65536:raise ValueError()
            body=self.rfile.read(size)
            if len(body)!=size:raise ValueError()
            packet=payload(json.loads(body))
            code=202 if s.submit(packet) else 503
        except (ValueError,KeyError,TypeError,RecursionError,TimeoutError):code=403
        except OSError:code=503
        self.send_response(code)
        self.send_header('Cache-Control','no-store')
        self.send_header('Content-Length','0')
        self.end_headers()
def listener(submit):
    s=Receiver(('127.0.0.1',0),Post)
    s.secret=secrets.token_hex(24)
    s.submit=submit
    return s
def launch(exe,item):
    p=subprocess.Popen([str(exe),'--cat-stdin'],cwd=exe.parent,stdin=subprocess.PIPE,
        stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
    with p.stdin:
        p.stdin.write(item)
    return p

def resolve_player(script, explicit=None):
    """Resolve only the package, known build/legacy layouts, or a user's explicit file."""
    def checked(p):
        if not p.is_absolute() or p.as_posix().startswith('//') or p.name.lower() != 'aurora.exe':
            raise ValueError('Use an absolute local path to a trusted Aurora.exe.')
        real = p.resolve()
        if real.as_posix().startswith('//') or real.name.lower() != 'aurora.exe' or not real.is_file():
            raise ValueError('Trusted local Aurora.exe not found. Unzip the full player or use --player.')
        return real
    if explicit is not None:
        return checked(Path(explicit))
    here = Path(script).resolve().parent
    if here.name.lower() == 'cat' and here.parent.name.lower() == 'tools':
        root = here.parent.parent
        if (root / 'Aurora.exe').is_file():
            return checked(root / 'Aurora.exe')
        if (root / 'Build.cmd').is_file() and (root / 'build' / 'Aurora' / 'Aurora.exe').is_file():
            return checked(root / 'build' / 'Aurora' / 'Aurora.exe')
    elif (here / 'Aurora.exe').is_file():
        return checked(here / 'Aurora.exe')
    elif here.name == '猫抓隔离入口':
        # Compatibility with the previously shipped sibling -Local output.
        # Never select a random/newest player if more than one could match.
        rc = re.fullmatch(r'bridge-(rc[0-9]+)\.py', Path(script).name, re.I)
        version = r'[0-9]+\.[0-9]+\.[0-9]+'
        suffix = '-' + rc[1] if rc else r'(?:-rc[0-9]+)?'
        pattern = re.compile(r'Aurora-' + version + suffix + '-Local', re.I)
        choices = [d / 'Aurora.exe' for d in here.parent.iterdir()
                   if pattern.fullmatch(d.name) and (d / 'Aurora.exe').is_file()]
        if len(choices) == 1:
            return checked(choices[0])
        if len(choices) > 1:
            raise ValueError('Multiple local players; choose the intended trusted Aurora.exe with --player.')
    raise ValueError('Aurora.exe not found. Unzip the full player or use --player with its absolute path.')

def main(argv=None):
    parser = argparse.ArgumentParser(description='Manual Cat Catch receiver for Aurora (no auto-setup).')
    parser.add_argument('--player', metavar='FULL_PATH', help='absolute local path to your trusted Aurora.exe')
    parser.add_argument('--check-player', action='store_true', help='print the selected executable and exit; no listener or player is started')
    args = parser.parse_args(argv)
    try:
        exe = resolve_player(__file__, args.player)
    except (OSError, ValueError) as exc:
        parser.exit(2, 'Aurora: %s\n' % exc)
    if args.check_player:
        print(exe)
        return
    try:
        import tkinter as tk
    except ImportError:
        parser.exit(2, 'Install Python 3.10+ with Tcl/Tk to use the optional bridge.\n')
    import queue
    jobs=queue.Queue(4)
    def submit(data):
        try:jobs.put_nowait(data);return True
        except queue.Full:return False
    # A cold-start Aurora stays alive. Do not block the dispatch thread waiting for it.
    def dispatch():
        while True:
            item=jobs.get()
            try:
                p=launch(exe,item)
                try:
                    if p.wait(timeout=.8):print('Transfer failed')
                except subprocess.TimeoutExpired:pass
            except OSError:print('Player unavailable')
            finally:del item
    with listener(submit) as server:
        try:
            root=tk.Tk()
        except tk.TclError:
            parser.exit(2, 'Unable to open pairing window. Check Tcl/Tk and your Windows desktop session.\n')
        root.title('Aurora · 猫抓隔离入口')
        tk.Label(root,text='仅手动发送 · 关闭窗口即停用 · 请勿分享临时请求头',pady=12).pack()
        for value in ('http://127.0.0.1:%d/play'%server.server_port,json.dumps({'X-Aurora':server.secret})):
            e=tk.Entry(root,width=72);e.insert(0,value);e.configure(state='readonly');e.pack(padx=18,pady=9)
        threading.Thread(target=dispatch,daemon=True).start()
        threading.Thread(target=server.serve_forever,daemon=True).start()
        root.mainloop()
        server.shutdown()

if __name__ == '__main__':
    main()
