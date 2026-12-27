# SPDX-License-Identifier: GPL-3.0-or-later
"""Compatibility launcher for the existing Windows mpv: protocol, public streams only."""
import base64
import ctypes
import re
import subprocess
import sys
from urllib.parse import unquote, urlsplit, parse_qsl
from pathlib import Path

# The OS protocol's first command-line hop is not a private channel. Never use it for cookies or signed URLs.
SENSITIVE = {'token','access_token','auth','authorization','signature','sig','sign','policy','key-pair-id','jwt','apikey','api_key','session','sessionid','cookie','password','passwd','secret','credential','hdnea','hdnts','wssecret','wstime'}
MEDIA_KEYS={'u','url','a','audio','audiourl','r','referer','referrer','w','weburl'}
def safe_url(s):
    p=urlsplit(s)
    if p.scheme.lower() not in ('http','https') or not p.hostname or p.username is not None or p.password is not None:
        raise ValueError('invalid public URL')
    if any(k.lower() in SENSITIVE or k.lower().startswith(('x-amz-','x-goog-')) for k,_ in parse_qsl(p.query,keep_blank_values=True,max_num_fields=256)):
        raise ValueError('use private receiver')
def decode(s):
    s=unquote(s)
    if s.lower().startswith(('https://','http://')):return s
    s=s.replace(' ','+').replace('-','+').replace('_','/')
    return base64.b64decode(s+'='*(-len(s)%4),validate=True).decode('utf-8')
def checked(raw):
    if not raw.lower().startswith('mpv:') or any(ord(c)<32 or ord(c)==127 for c in raw) or not 0<len(raw.encode('utf-8'))<=65536:
        raise ValueError('invalid protocol')
    body=raw[4:].lstrip('/')
    low=body.lower()
    if low.startswith(('https//','http//')):
        safe_url(body.replace('//', '://', 1))
    elif low.startswith(('http%3a','https%3a')):
        safe_url(unquote(body))
    elif low.startswith(('http://','https://')):
        safe_url(body)
    else:
        route, sep, query = body.partition('?')
        action, _, positional=route.partition('/')
        if action.lower() not in ('play','dlss5') or '#' in body: raise ValueError('invalid route')
        if positional: safe_url(decode(positional))
        parts=query.split('&') if sep else []
        if len(parts)>48: raise ValueError('invalid fields')
        for part in parts:
            if not part: continue
            key, equal, value=part.partition('=')
            if not equal: raise ValueError('invalid field')
            key=unquote(key).lower()
            if key in ('c','cookie') and unquote(value):raise ValueError('use private receiver')
            if key in MEDIA_KEYS and value: safe_url(decode(value))
    return (raw+'\n').encode('utf8')
def launch(raw, exe=None, popen=subprocess.Popen):
    data=checked(raw)
    exe=Path(exe) if exe else Path(__file__).resolve().parent.parent.parent/'Aurora.exe'
    if not exe.is_file():raise OSError('player missing')
    p=popen([str(exe),'--cat-stdin'],cwd=str(exe.parent),stdin=subprocess.PIPE,
            stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,shell=False,creationflags=subprocess.CREATE_NO_WINDOW)
    with p.stdin: p.stdin.write(data)
    try: return p.wait(timeout=.8)
    except subprocess.TimeoutExpired: return 0
def main():
    try:
        if len(sys.argv)!=2:raise ValueError('invalid argument')
        return launch(sys.argv[1])
    except (OSError,ValueError,UnicodeError):
        ctypes.windll.user32.MessageBoxW(None,'该链接不适合普通协议入口或启动失败。带 Cookie/鉴权链接请使用 Aurora 的猫抓安全接收端。','Aurora Player',0x30)
        return 2
if __name__=='__main__':sys.exit(main())