"""Local engine initialization. No remote downloads or redistribution."""
from pathlib import Path
import json, shutil, os, stat, re, secrets

ROOT=Path(__file__).resolve().parent
RUNTIME=ROOT/"runtime"
STATE=ROOT/"frontend-state.json"
BRIDGE="""-- Aurora IPC bridge: not the original switcher.
local mp=require 'mp'
local n=0
mp.register_script_message("switch-engine",function()
    n=n+1
    mp.set_property_number("user-data/aurora-switch-request",n)
end)
"""

def atomic_write(path,text):
    path=Path(path);tmp=path.with_suffix(path.suffix+".tmp")
    tmp.write_text(text,encoding="utf-8")
    os.replace(tmp,path)

def ignored(folder,names):
    omit=[]
    for name in names:
        p=Path(folder)/name
        if name.lower() in {".git","cache","watch_later","danmaku-history.json","switch.lua","__pycache__","cookies.txt","cookie.txt","credentials.json","tokens.json","auth.json"} or name.lower().endswith((".log",".log1",".bak",".dlss5oneclick")):
            omit.append(name);continue
        try:
            st=p.lstat()
            if p.is_symlink() or getattr(st,"st_file_attributes",0)&getattr(stat,"FILE_ATTRIBUTE_REPARSE_POINT",0):
                omit.append(name)
        except OSError:omit.append(name)
    return omit

def engine_entry(kind,exe,config):
    cfg=Path(config)
    return {"kind":kind,"exe":str(exe),"config":str(config),
        "enhancements": all((cfg/"scripts"/n).is_file() for n in ("nvidia.lua","shaders.lua")),
        "vfg":(cfg/"scripts/vfg.lua").is_file(),
        "dlss_hud":(cfg/"scripts/dlss5_hud.lua").is_file()}

def clone_dual(source):
    """Copy a user-authorized, existing installation into a new local private runtime.
    Fail if the destination already exists rather than overwriting model/config state.
    """
    source=Path(source).resolve()
    for name in ("mpv.lite","mpv-dlss5"):
        if not (source/name/"mpv.exe").is_file() or not (source/name/"portable_config").is_dir():
            raise ValueError("The selected directory is not a compatible dual MPV installation")
    RUNTIME.mkdir(exist_ok=True)
    target=RUNTIME/"dual"
    if target.exists():
        raise FileExistsError("Local dual runtime already exists. It was not overwritten.")
    stage=RUNTIME/("dual-import-"+secrets.token_hex(5))
    stage.mkdir()
    result={}
    for name,kind in (("mpv.lite","lite"),("mpv-dlss5","dlss")):
        dest=stage/name
        shutil.copytree(source/name,dest,ignore=ignored)
        config=dest/"portable_config"
        (config/"scripts").mkdir(exist_ok=True)
        (config/"watch_later").mkdir(exist_ok=True)
        atomic_write(config/"scripts/aurora_bridge.lua",BRIDGE)
        if kind=="dlss":
            ini=dest/"ReShade.ini"
            if ini.exists():
                txt=ini.read_text(encoding="utf-8-sig",errors="replace")
                # ReShade may use a user-specific cache location. Keep this clone isolated.
                cache=dest/"aurora-cache";cache.mkdir(exist_ok=True)
                txt=re.sub(r"(?m)^IntermediateCachePath=.*$",lambda _: "IntermediateCachePath="+str(target/name/"aurora-cache"),txt)
                atomic_write(ini,txt)
        result[kind]=engine_entry(kind,dest/"mpv.exe",config)
    stage.rename(target)
    for entry in result.values():
        for key in ("exe","config"):entry[key]=str(target/Path(entry[key]).relative_to(stage))
    return result

def standalone(exe):
    exe=Path(exe).resolve()
    if not exe.is_file() or exe.name.lower()!="mpv.exe":raise ValueError("Select an existing mpv.exe")
    cfg=RUNTIME/"standalone"/"portable_config"
    cfg.mkdir(parents=True,exist_ok=True)
    (cfg/"scripts").mkdir(exist_ok=True)
    (cfg/"watch_later").mkdir(exist_ok=True)
    ini=cfg/"mpv.conf"
    if not ini.exists():atomic_write(ini,"vo=gpu-next\nhwdec=auto-safe\nkeep-open=yes\nidle=yes\nvolume-max=100\n")
    atomic_write(cfg/"scripts/aurora_bridge.lua",BRIDGE)
    return {"standard":engine_entry("standard",exe,cfg)}

def discover():
    try:
        p=shutil.which("mpv.exe") or shutil.which("mpv")
        if p:return standalone(p)
    except Exception:pass
    return {}

def read_neural(entry):
    """Read config state only. It is not evidence that neural rendering ran."""
    try:
        ini=Path(entry["exe"]).parent/"ReShade.ini"
        t=ini.read_text(encoding="utf-8-sig",errors="replace")
        v=re.search(r"(?m)^NeuralUplift\s*=\s*([01])",t)
        return None if v is None else (v.group(1)=="1")
    except (OSError,KeyError):return None

def ffmpeg_path(engines):
    for e in engines.values():
        p=Path(e["exe"]).with_name("ffmpeg.exe")
        if p.is_file():return str(p)
    return shutil.which("ffmpeg") or None

if __name__=="__main__":
    import argparse
    ap=argparse.ArgumentParser(description="Use an existing local MPV installation, without distributing its binaries.")
    ap.add_argument("directory",help="Folder containing mpv.lite and mpv-dlss5")
    args=ap.parse_args()
    profiles=clone_dual(args.directory)
    state={"engines":profiles,"engine":"lite","records":[],"preset":"高清动漫 · ArtCNN","volume":65}
    atomic_write(STATE,json.dumps(state,ensure_ascii=False,indent=2))
    print("Created independent local engine profiles:",", ".join(profiles))
