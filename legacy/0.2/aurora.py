# -*- coding: utf-8 -*-
"""Aurora — local MPV front-end prototype; no external services."""
import json, math, os, queue, subprocess, sys, threading, time, tkinter as tk, ctypes, hashlib, secrets
from pathlib import Path
from tkinter import filedialog, messagebox, ttk
import engine_profiles as profiles

# Prevent Windows DPI virtualization from giving the MPV child a different
# coordinate system than the parent window (particularly on 4K monitors).
if os.name=="nt":
    try:
        ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    except Exception:
        try: ctypes.windll.user32.SetProcessDPIAware()
        except Exception: pass
ROOT = Path(__file__).resolve().parent
STATE = ROOT / "frontend-state.json"
VIDEO_EXT = {".mp4",".mkv",".mov",".webm",".avi",".m4v",".ts",".m2ts",".flv",".wmv",".mpg",".mpeg"}
BG="#0b111b"; SIDEBAR="#101926"; PANEL="#172433"; PANEL2="#1d2d3c"; TEXT="#f0f3f8"; SUB="#a2b0c2"; ACCENT="#81dbd3"; DIM="#60748a"
FONT="Microsoft YaHei UI"
PRESETS={"原始 / 默认":"nil","高清动漫 · ArtCNN":"Preset_4K_Anime","老番修复 · ArtCNN DS":"Preset_4K_OldAnime","实拍电影 · FSRCNNX":"Preset_4K_Film","真人 / 低清 · RTX VSR":"VSR"}
BUILTIN=["builtin:极光","builtin:暮光","builtin:深海"]
ENGINE_NAMES={"lite":"Lite · 原版画质","dlss":"DLSS5 · 原版神经渲染","standard":"MPV · 标准播放"}

def read_state():
    try:
        x=json.loads(STATE.read_text(encoding="utf-8"))
        if isinstance(x,dict): return x
    except (OSError,ValueError): pass
    return {}
def save_state(data):
    tmp=STATE.with_suffix(".tmp")
    tmp.write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding="utf-8")
    os.replace(tmp,STATE)
def duration(t):
    if t is None: return "00:00"
    s=max(0,int(t)); return f"{s//3600}:{s//60%60:02}:{s%60:02}" if s>=3600 else f"{s//60:02}:{s%60:02}"
def quiet_args():
    return {"creationflags":getattr(subprocess,"CREATE_NO_WINDOW",0)} if os.name=="nt" else {}

class MPV:
    def __init__(self,root,notify):
        self.root=root; self.notify=notify; self.proc=None; self.pipe=None; self.jobs=queue.Queue(); self.answers=queue.Queue(); self.gen=0; self.stopping=False
        threading.Thread(target=self.worker,daemon=True).start()
        root.after(30,self.dispatch)
    def start(self,exe,config,wid,path,restore=None):
        if self.proc and self.proc.poll() is None:
            self.send(["loadfile",str(path),"replace"]); return
        self.gen+=1
        self.pipe=r"\\.\pipe\auroraplayer-"+secrets.token_hex(12)
        args=[str(exe),f"--config-dir={config}", f"--input-ipc-server={self.pipe}",(f"--wid={wid}" if wid is not None else "--geometry=1060x600"),"--idle=yes","--force-window=yes","--keep-open=yes","--no-resume-playback","--no-save-position-on-quit","--no-input-default-bindings",("--no-osc" if wid is not None else "--osc=yes"),f"--log-file={ROOT/'mpv-session.log'}"]
        if restore:
            args += ["--pause=yes",f"--start={restore.get('time-pos') or 0}"]
            for k in ("speed","volume","mute","sub-delay","audio-delay"):
                if restore.get(k) is not None:args.append("--"+k+"="+("yes" if restore[k] is True else "no" if restore[k] is False else str(restore[k])))
        args += ["--",str(path)]
        self.proc=subprocess.Popen(args,cwd=str(exe.parent),stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,**quiet_args())
    def send(self,cmd,callback=None):
        if self.proc and self.proc.poll() is None: self.jobs.put((self.gen,self.pipe,[cmd],callback,False)); return True
        return False
    def query(self,props,callback):
        if self.proc and self.proc.poll() is None: self.jobs.put((self.gen,self.pipe,[["get_property",p] for p in props],callback,True));return True
        return False
    def worker(self):
        i=0
        while True:
            task=self.jobs.get()
            if task is None: return
            gen,pipe,commands,cb,multi=task
            if gen!=self.gen: continue
            ans=[]
            try:
                until=time.monotonic()+5
                while True:
                    try: f=open(pipe,"r+b",buffering=0); break
                    except OSError:
                        if time.monotonic()>until or gen!=self.gen: raise
                        time.sleep(.06)
                with f:
                    for cmd in commands:
                        i+=1
                        f.write((json.dumps({"command":cmd,"request_id":i},ensure_ascii=False)+"\n").encode("utf-8"))
                        while True:
                            line=f.readline()
                            if not line: raise OSError("IPC connection closed")
                            obj=json.loads(line)
                            if obj.get("request_id")==i: break
                        ans.append(obj)
                val=ans if multi else ans[0]
            except Exception as exc: val={"error":str(exc)}
            self.answers.put((gen,cb,val))
    def dispatch(self):
        if self.stopping:return
        try:
            while True:
                gen,cb,result=self.answers.get_nowait()
                if gen==self.gen and cb: cb(result)
        except queue.Empty: pass
        self.root.after(30,self.dispatch)
    def close_process(self):
        self.gen+=1
        if self.proc and self.proc.poll() is None:
            # Send orderly quit over a dedicated connection, then terminate only our child if needed.
            try:
                with open(self.pipe,"wb",buffering=0) as f:f.write(b'{"command":["quit"]}\n')
                self.proc.wait(timeout=3)
            except Exception:
                if self.proc.poll() is None:self.proc.terminate();self.proc.wait(timeout=3)
        self.proc=None;self.pipe=None
    def stop(self):
        self.stopping=True;self.close_process();self.jobs.put(None)

class App:
    def __init__(self,root):
        self.root=root; self.state=read_state()
        self.engines={k:e for k,e in self.state.get("engines",{}).items() if k in ENGINE_NAMES and Path(e.get("exe","")).is_file() and Path(e.get("config","")).is_dir()}
        if not self.engines:self.engines=profiles.discover()
        self.engine=self.state.get("engine","lite")
        if self.engine not in self.engines:self.engine=next(iter(self.engines),"standard")
        self.engine_var=tk.StringVar(value=ENGINE_NAMES[self.engine]);self.switching=False;self.last_bridge=0;self.restore_pending=None;self.importing=False
        self.exe=Path(self.engines.get(self.engine,{}).get("exe","mpv.exe"))
        self.records=[str(p) for p in self.state.get("records",[]) if Path(p).is_file()]
        self.positions=self.state.get("positions",{}) if isinstance(self.state.get("positions",{}),dict) else {}
        self.wallpapers=[p for p in self.state.get("wallpapers",BUILTIN) if p in BUILTIN or Path(p).is_file()] or BUILTIN[:]
        self.wallidx=int(self.state.get("wallidx",0))%len(self.wallpapers)
        self.selected=None; self.page="home"; self.current=None; self.lastvals={};self.polling=False;self.dragging=False
        self.preset=tk.StringVar(value=self.state.get("preset","高清动漫 · ArtCNN"))
        if self.preset.get() not in PRESETS:self.preset.set("高清动漫 · ArtCNN")
        self.vfg=tk.BooleanVar(value=False);self.search=tk.StringVar();self.msg=tk.StringVar(value="就绪 · 本地播放，无需联网")
        root.tk.call("tk","scaling",1.333333);root.title("AURORA 0.2  ·  极光放映室"); root.geometry("1240x780");root.minsize(950,640);root.configure(bg=BG)
        self.icon=tk.PhotoImage(width=32,height=32);self.icon.put("#0c1723",to=(0,0,32,32))
        for yy in range(5,27):
            width=max(1,11-abs(yy-16));self.icon.put(ACCENT,to=(16-width,yy,16+width,yy+1))
        root.iconphoto(True,self.icon)
        style=ttk.Style(root);style.theme_use("clam")
        style.configure("Aurora.TCombobox",fieldbackground=PANEL2,background=PANEL2,foreground=TEXT,arrowcolor=ACCENT,bordercolor=PANEL2,lightcolor=PANEL2,darkcolor=PANEL2,padding=7)
        style.map("Aurora.TCombobox",fieldbackground=[("readonly",PANEL2)],foreground=[("readonly",TEXT)],selectbackground=[("readonly",PANEL2)],selectforeground=[("readonly",TEXT)])
        root.option_add("*TCombobox*Listbox.background",PANEL2);root.option_add("*TCombobox*Listbox.foreground",TEXT)
        self.nav=tk.Frame(root,bg=SIDEBAR,width=205);self.nav.pack(side="left",fill="y");self.nav.pack_propagate(False)
        self.main=tk.Frame(root,bg=BG);self.main.pack(side="left",fill="both",expand=True)
        self.label(self.nav,"✦  AURORA",22,ACCENT,bg=SIDEBAR,bold=True).pack(anchor="w",padx=22,pady=(28,0))
        self.label(self.nav,"极 光 放 映 室",10,SUB,bg=SIDEBAR).pack(anchor="w",padx=24,pady=(4,30))
        self.label(self.nav,"  媒 体 空 间",10,DIM,bg=SIDEBAR).pack(anchor="w",padx=14)
        self.navbuttons={}
        for key,title in [("home","⌂    首页"),("library","▦    本地片库"),("player","▷    正在播放"),("settings","⚙    外观与引擎")]:
            b=self.button(self.nav,title,lambda k=key:self.show(k),bg=SIDEBAR,fg=SUB,anchor="w",padx=18)
            b.pack(fill="x",padx=12,pady=4); self.navbuttons[key]=b
        self.label(self.nav,"  引 擎",10,DIM,bg=SIDEBAR).pack(anchor="w",padx=14,pady=(34,7))
        self.engine_side=self.label(self.nav,"MPV  ·  GPU Next",11,TEXT,bg=SIDEBAR,bold=True);self.engine_side.pack(anchor="w",padx=23)
        self.label(self.nav,"本地优先 / 离线可用",10,SUB,bg=SIDEBAR).pack(anchor="w",padx=23,pady=5)
        self.button(self.nav,"＋  打开影片",self.add_files,bg=ACCENT,fg=BG,bold=True).pack(side="bottom",fill="x",padx=18,pady=22)
        self.label(self.nav,"PREVIEW  /  0.2",10,DIM,bg=SIDEBAR).pack(side="bottom",anchor="w",padx=23)
        top=tk.Frame(self.main,bg=BG);top.pack(fill="x",padx=28,pady=(20,12))
        self.heading=self.label(top,"发现",24,TEXT,bg=BG,bold=True);self.heading.pack(side="left")
        self.button(top,"壁纸 ↻",self.next_wall,bg=PANEL,fg=ACCENT).pack(side="right",padx=(10,0))
        search=tk.Entry(top,textvariable=self.search,bg=PANEL,fg=TEXT,insertbackground=TEXT,relief="flat",font=(FONT,11),width=24);search.pack(side="right",ipady=7); search.bind("<Return>",lambda e:self.show("library"))
        self.label(top,"搜索",10,SUB,bg=BG).pack(side="right",padx=9)
        self.body=tk.Frame(self.main,bg=BG);self.body.pack(fill="both",expand=True,padx=28,pady=(0,12))
        self.footer=self.label(self.main,"",10,SUB,bg=BG);self.footer.configure(textvariable=self.msg);self.footer.pack(anchor="w",padx=30,pady=(0,10))
        self.home=tk.Frame(self.body,bg=BG)
        self.hero=tk.Canvas(self.home,bg=PANEL,highlightthickness=0,height=295);self.hero.pack(fill="both",expand=True)
        self.hero.bind("<Configure>",lambda e:self.render_hero())
        self.hero.bind("<Button-1>",self.hero_click)
        row=tk.Frame(self.home,bg=BG);row.pack_forget()
        self.label(row,"最近与片库",18,TEXT,bg=BG,bold=True).pack(side="left")
        self.button(row,"添加文件夹",self.add_folder,bg=PANEL,fg=ACCENT).pack(side="right")
        self.button(row,"查看全部 →",lambda:self.show("library"),bg=BG,fg=SUB).pack(side="right")
        self.home_cards=tk.Frame(self.home,bg=BG); self.home_cards.pack_forget()
        self.library=tk.Frame(self.body,bg=BG)
        libtop=tk.Frame(self.library,bg=BG);libtop.pack(fill="x",pady=(0,12))
        self.label(libtop,"本地媒体 · 双击播放",13,SUB,bg=BG).pack(side="left")
        self.button(libtop,"＋ 文件",self.add_files,bg=PANEL,fg=ACCENT).pack(side="right")
        self.button(libtop,"＋ 文件夹",self.add_folder,bg=PANEL,fg=ACCENT).pack(side="right",padx=8)
        self.button(libtop,"从片库移除",self.remove_selected,bg=PANEL,fg=SUB).pack(side="right")
        self.liblist=tk.Listbox(self.library,bg=PANEL,fg=TEXT,selectbackground="#275363",selectforeground=TEXT,highlightthickness=0,relief="flat",font=(FONT,12),activestyle="none");self.liblist.pack(fill="both",expand=True);self.liblist.bind("<Double-Button-1>",lambda e:self.play_selected());self.liblist.bind("<Return>",lambda e:self.play_selected())
        self.player=tk.Frame(self.body,bg=BG)
        self.nowtitle=self.label(self.player,"尚未播放",13,TEXT,bg=BG,bold=True);self.nowtitle.pack(anchor="w",pady=(0,8))
        enginebar=tk.Frame(self.player,bg=BG);enginebar.pack(fill="x",pady=(0,7))
        self.label(enginebar,"播放引擎",10,SUB,bg=BG).pack(side="left",padx=(0,8))
        self.engine_combo=ttk.Combobox(enginebar,textvariable=self.engine_var,values=[ENGINE_NAMES[x] for x in self.engines],state="readonly",style="Aurora.TCombobox",width=25);self.engine_combo.pack(side="left");self.engine_combo.bind("<<ComboboxSelected>>",lambda e:self.select_engine())
        self.label(enginebar,"Alt+6 切换原版引擎",9,SUB,bg=BG).pack(side="left",padx=8)
        self.speed_var=tk.StringVar(value="1.00")
        self.speed_combo=ttk.Combobox(enginebar,textvariable=self.speed_var,values=["0.50","0.75","1.00","1.25","1.50","2.00"],state="readonly",style="Aurora.TCombobox",width=6);self.speed_combo.pack(side="right");self.speed_combo.bind("<<ComboboxSelected>>",lambda e:self.cmd("set_property","speed",float(self.speed_var.get())))
        self.label(enginebar,"倍速",10,SUB,bg=BG).pack(side="right",padx=7)
        self.video=tk.Frame(self.player,bg="#000000",height=320);self.video.pack(fill="both",expand=True);self.video.pack_propagate(False)
        self.video.bind("<Button-1>",lambda e:self.toggle())
        self.native_panel=tk.Frame(self.video,bg=PANEL)
        self.label(self.native_panel,"DLSS5 独立播放窗口",20,TEXT,bg=PANEL,bold=True).pack(pady=(48,12))
        self.label(self.native_panel,"为保持原版 ReShade / 神经渲染呈现路径，视频在独立窗口中输出。\n下方的控制、进度、倍速与引擎切换仍然由 Aurora 管理。",11,SUB,bg=PANEL,justify="center",wraplength=650).pack(pady=8)
        self.button(self.native_panel,"显示播放器窗口",self.raise_native,bg=ACCENT,fg=BG,bold=True).pack(pady=18)
        self.label(self.native_panel,"在视频窗口按 F6 切换神经渲染；Alt+6 返回 Lite。",10,SUB,bg=PANEL).pack()
        controls=tk.Frame(self.player,bg=BG);controls.pack(fill="x",pady=8)
        self.time_label=self.label(controls,"00:00 / 00:00",10,SUB,bg=BG);self.time_label.pack(side="left")
        self.slider=tk.Scale(controls,from_=0,to=1000,orient="horizontal",showvalue=False,bg=BG,troughcolor=PANEL2,activebackground=ACCENT,highlightthickness=0,sliderrelief="flat",length=300,width=8,sliderlength=14);self.slider.pack(side="left",fill="x",expand=True,padx=12);self.slider.bind("<ButtonPress-1>",lambda e:setattr(self,"dragging",True));self.slider.bind("<ButtonRelease-1>",self.seek)
        self.button(controls,"⏮",lambda:self.relative(-10),bg=PANEL).pack(side="left",padx=3)
        self.play_btn=self.button(controls,"▷ 播放",self.toggle,bg=ACCENT,fg=BG,bold=True);self.play_btn.pack(side="left",padx=3)
        self.button(controls,"⏭",lambda:self.relative(10),bg=PANEL).pack(side="left",padx=3)
        self.button(controls,"全屏",self.fullscreen,bg=PANEL).pack(side="right",padx=3)
        self.full=False
        self.volume=tk.Scale(controls,from_=0,to=100,orient="horizontal",showvalue=False,bg=BG,troughcolor=PANEL2,highlightthickness=0,width=8,length=80,sliderlength=13,command=self.set_volume);self.volume.set(int(self.state.get("volume",65)));self.volume.pack(side="right",padx=7)
        self.label(controls,"音量",10,SUB,bg=BG).pack(side="right")
        enhance=tk.Frame(self.player,bg=PANEL);enhance.pack(fill="x",pady=(0,2))
        self.label(enhance,"  画质",11,TEXT,bg=PANEL,bold=True).pack(side="left",padx=8,pady=12)
        self.preset_combo=combo=ttk.Combobox(enhance,textvariable=self.preset,values=list(PRESETS),state="readonly",style="Aurora.TCombobox",width=25);combo.pack(side="left",padx=4);combo.bind("<<ComboboxSelected>>",lambda e:self.apply_preset())
        self.vfg_btn=self.button(enhance,"AI 补帧 · 关",self.toggle_vfg,bg=PANEL2,fg=ACCENT);self.vfg_btn.pack(side="left",padx=10)
        self.dlss_btn=self.button(enhance,"RTX VSR 切换",self.toggle_dlss_vsr,bg=PANEL2,fg=ACCENT)
        self.neural_label=self.label(enhance,"F6 · 神经渲染",9,SUB,bg=PANEL)
        self.info=self.label(enhance,"等待片源",10,SUB,bg=PANEL);self.info.pack(side="right",padx=12)
        self.settings=tk.Frame(self.body,bg=BG)
        self.label(self.settings,"外观",18,TEXT,bg=BG,bold=True).pack(anchor="w",pady=(9,12))
        self.label(self.settings,"选择自己的壁纸，可导入多张并循环切换；仅影响前端，不改变视频画面。",11,SUB,bg=BG).pack(anchor="w",pady=5)
        wrow=tk.Frame(self.settings,bg=BG);wrow.pack(fill="x",pady=12)
        self.button(wrow,"导入本地壁纸",self.add_walls,bg=ACCENT,fg=BG,bold=True).pack(side="left")
        self.button(wrow,"下一张壁纸",self.next_wall,bg=PANEL,fg=ACCENT).pack(side="left",padx=10)
        self.button(wrow,"恢复内置壁纸",self.reset_wall,bg=PANEL,fg=SUB).pack(side="left")
        self.wall_label=self.label(self.settings,"",12,TEXT,bg=BG);self.wall_label.pack(anchor="w",pady=10)
        self.label(self.settings,"播放引擎",18,TEXT,bg=BG,bold=True).pack(anchor="w",pady=(30,8))
        self.engine_label=self.label(self.settings,str(self.exe),10,SUB,bg=BG,wraplength=760,justify="left");self.engine_label.pack(anchor="w")
        self.button(self.settings,"绑定标准 mpv.exe",self.pick_engine,bg=PANEL,fg=ACCENT).pack(anchor="w",pady=8)
        self.button(self.settings,"导入原版双引擎目录",self.import_dual,bg=PANEL,fg=ACCENT).pack(anchor="w",pady=8)
        self.label(self.settings,"需要自备 MPV / 运行库。原版双引擎导入会创建独立本地副本，不覆盖源安装，也不会上传。",10,SUB,bg=BG,wraplength=740,justify="left").pack(anchor="w",pady=5)
        self.label(self.settings,"画质设置保存在原型专用配置目录；不会覆盖正式 MPV。\nRTX 增强仍依赖显卡、驱动与片源。高速补帧会暂时停用 RTX 超分 / HDR。",11,SUB,bg=BG,justify="left",wraplength=760).pack(anchor="w",pady=12)
        self.search.trace_add("write",lambda *_:self.refresh_list())
        self.mpv=MPV(root,self.notify); self.wall_image=None; self.wall_cached=None; self.thumb_images={};self.thumb_pending=set();self.thumb_results=queue.Queue();root.after(200,self.thumb_dispatch)
        root.protocol("WM_DELETE_WINDOW",self.close); root.bind("<Escape>",lambda e:self.exit_full());root.bind("<Control-o>",lambda e:self.add_files());root.bind("<space>",self.space);root.bind("<Alt-Key-6>",lambda e:self.cycle_engine())
        self.refresh_engine_ui();self.refresh();self.show("home");self.root.after(700,self.poll)
    def label(self,parent,text,size=11,fg=TEXT,bg=PANEL,bold=False,**kw):
        return tk.Label(parent,text=text,font=(FONT,size,"bold" if bold else "normal"),fg=fg,bg=bg,**kw)
    def button(self,parent,text,cmd,bg=PANEL,fg=TEXT,bold=False,anchor="center",padx=13):
        b=tk.Button(parent,text=text,command=cmd,bg=bg,fg=fg,activebackground="#304a5d" if bg!=ACCENT else "#b5eee5",activeforeground=fg,relief="flat",borderwidth=0,highlightthickness=0,font=(FONT,11,"bold" if bold else "normal"),padx=padx,pady=8,cursor="hand2",anchor=anchor);return b
    def notify(self,msg):self.msg.set(msg)
    def persist(self):
        self.state.update({"engines":self.engines,"engine":self.engine,"records":self.records,"wallpapers":self.wallpapers,"wallidx":self.wallidx,"preset":self.preset.get(),"positions":self.positions,"volume":self.volume.get()})
        save_state(self.state)
    def show(self,page):
        self.page=page
        for p in (self.home,self.library,self.player,self.settings):p.pack_forget()
        getattr(self,page).pack(fill="both",expand=True)
        for key,b in self.navbuttons.items():b.configure(bg=PANEL2 if key==page else SIDEBAR,fg=ACCENT if key==page else SUB)
        self.heading.configure(text={"home":"发现","library":"本地片库","player":"正在播放","settings":"外观与引擎"}[page])
        if page=="home":self.refresh();self.render_hero()
        elif page=="library":self.refresh_list()
        elif page=="settings":self.update_wall_label()
    def update_wall_label(self):
        w=self.wallpapers[self.wallidx];self.wall_label.configure(text=f"当前壁纸  ·  {w.removeprefix('builtin:') if w.startswith('builtin:') else Path(w).name}   {self.wallidx+1}/{len(self.wallpapers)}")
    def next_wall(self):
        self.wallidx=(self.wallidx+1)%len(self.wallpapers);self.wall_cached=None;self.render_hero();self.update_wall_label();self.persist(); self.notify("壁纸已切换")
    def reset_wall(self):
        self.wallpapers=BUILTIN[:];self.wallidx=0;self.wall_cached=None;self.render_hero();self.update_wall_label();self.persist()
    def add_walls(self):
        ps=filedialog.askopenfilenames(title="选取本地壁纸",filetypes=[("图像","*.jpg *.jpeg *.png *.webp *.bmp"),("全部","*.*")])
        if ps:
            first=None
            for p in ps:
                if p not in self.wallpapers:self.wallpapers.append(p)
                if first is None:first=self.wallpapers.index(p)
            self.wallidx=first;self.wall_cached=None;self.render_hero();self.update_wall_label();self.persist()
    def render_hero(self):
        if self.page!="home":return
        c=self.hero;w=max(c.winfo_width(),500);h=max(c.winfo_height(),500);c.delete("all");wall=self.wallpapers[self.wallidx]
        if not wall.startswith("builtin:"):
            try:
                key=(wall,w,h)
                if self.wall_cached!=key:
                    ff=profiles.ffmpeg_path(self.engines)
                    if not ff:raise OSError("需要 FFmpeg 读取图像")
                    out=ROOT/"wallpaper-preview.png"
                    r=subprocess.run([str(ff),"-hide_banner","-loglevel","error","-y","-i",wall,"-vf",f"scale={w}:{h}:force_original_aspect_ratio=increase,crop={w}:{h},eq=brightness=-0.22:saturation=0.9","-frames:v","1",str(out)],capture_output=True,timeout=12,**quiet_args())
                    if r.returncode:raise ValueError("无法读取壁纸")
                    self.wall_image=tk.PhotoImage(file=str(out));self.wall_cached=key
                c.create_image(0,0,anchor="nw",image=self.wall_image)
            except Exception as e:
                self.notify("壁纸读取失败，显示内置背景");c.create_rectangle(0,0,w,h,fill=PANEL,outline="")
        else:
            themes={"builtin:极光":((8,20,32),(16,96,100),(112,194,169)),"builtin:暮光":((24,15,35),(102,48,89),(248,161,113)),"builtin:深海":((6,17,38),(28,70,126),(95,148,223))}
            dark,mid,light=themes.get(wall,themes[BUILTIN[0]])
            for i in range(120):
                t=i/119;rgb=tuple(int(dark[j]*(1-t)+mid[j]*t) for j in range(3));c.create_rectangle(i*w/120,0,(i+1)*w/120+1,h,fill="#%02x%02x%02x"%rgb,outline="")
            col="#%02x%02x%02x"%light
            for k in range(11):
                a=w*.58+k*w*.049; y=-40+k*11
                c.create_line(a-120,h+20,a+100,h*.42,a+170,y,fill=col,width=2,smooth=True,stipple="gray50")
            for k in range(26):
                x=w*.55+((k*97+31)%int(w*.43)); y=(k*53+17)%max(h-10,1)
                c.create_oval(x,y,x+2,y+2,fill=col,outline="")
            c.create_oval(w*.73,-h*.09,w*.73+h*.62,h*.53,outline=col,width=1)
            c.create_oval(w*.76,-h*.02,w*.76+h*.48,h*.46,outline=col,width=1)
            c.create_line(w*.68,h*.83,w*.80,h*.55,w*.88,h*.73,w*1.02,h*.36,fill="#234f62",width=2)
        # One immersive backdrop, with a compact hero and media shelf over it.
        c.create_rectangle(24,22, min(475,w-24), 269,fill="#101e2a",outline="#36505a")
        c.create_text(46,44,anchor="nw",text="✦  YOUR PRIVATE CINEMA",fill=ACCENT,font=(FONT,10,"bold"))
        c.create_text(41,78,anchor="nw",text="让每一帧",fill=TEXT,font=(FONT,28,"bold"))
        c.create_text(41,119,anchor="nw",text="值得细看",fill=TEXT,font=(FONT,28,"bold"))
        c.create_text(46,173,anchor="nw",text="你的影片，你的画质，你的放映室。",fill="#d3dfea",font=(FONT,11))
        c.create_rectangle(45,209,181,251,fill=ACCENT,outline="",tags="open");c.create_text(113,230,text="▷  打开影片",fill=BG,font=(FONT,11,"bold"),tags="open")
        c.create_rectangle(195,209,326,251,fill="#243c4d",outline="",tags="wall");c.create_text(260,230,text="↻ 切换壁纸",fill=TEXT,font=(FONT,11),tags="wall")
        c.create_text(w-22,24,anchor="ne",text=f"壁纸 {self.wallidx+1:02} / {len(self.wallpapers):02}",fill=TEXT,font=(FONT,10))
        c.create_rectangle(w-201,48,w-22,76,fill="#142532",outline="",tags="addwall");c.create_text(w-111,62,text="＋ 导入自己的壁纸",fill=TEXT,font=(FONT,10),tags="addwall")
        y=294
        c.create_rectangle(14,y,w-14,y+48,fill="#101d28",outline="#304654")
        c.create_text(34,y+16,anchor="nw",text="最近与片库",fill=TEXT,font=(FONT,18,"bold"))
        c.create_text(w-34,y+25,anchor="e",text="查看全部 →",fill=ACCENT,font=(FONT,11),tags="all")
        c.create_text(w-140,y+25,anchor="e",text="＋ 添加文件夹",fill=TEXT,font=(FONT,10),tags="folder")
        paths=self.records[-4:][::-1]
        if not paths:
            c.create_text(34,y+68,anchor="nw",text="片库还是空的",fill=TEXT,font=(FONT,15,"bold"))
            c.create_text(34,y+102,anchor="nw",text="导入本地电影、剧集或动漫，开始你的私人放映室。",fill=SUB,font=(FONT,11))
            c.create_rectangle(34,y+139,169,y+175,fill="#243c4d",outline="",tags="open");c.create_text(101,y+157,text="添加影片",fill=ACCENT,font=(FONT,11),tags="open")
        else:
            gap=12;cw=(w-68-gap*3)/4;top=y+55
            for i,path in enumerate(paths):
                l=34+i*(cw+gap);right=l+cw;bottom=min(h-27,top+195);thumbh=max(52,min(112,bottom-top-47));tag="media"+str(i)
                c.create_rectangle(l,top,right,bottom,fill="#152633",outline="#335465",tags=tag)
                self.request_thumb(path)
                im=self.thumb_images.get(path)
                if im: c.create_image(l+cw/2,top+thumbh/2,image=im,anchor="center",tags=tag)
                else:
                    c.create_rectangle(l+1,top+1,right-1,top+thumbh,fill="#263c4a",outline="",tags=tag)
                    c.create_text(l+cw/2,top+thumbh/2,text="▷",fill=ACCENT,font=(FONT,25),tags=tag)
                f=Path(path);title=f.stem[:22]+("…" if len(f.stem)>22 else "")
                c.create_text(l+10,top+thumbh+7,anchor="nw",text=title,fill=TEXT,font=(FONT,11,"bold"),tags=tag)
                c.create_text(l+10,top+thumbh+30,anchor="nw",text=f.suffix[1:].upper()+"  ·  本地视频",fill=SUB,font=(FONT,9),tags=tag)
    def request_thumb(self,path):
        if path in self.thumb_images or path in self.thumb_pending:return
        self.thumb_pending.add(path)
        def extract():
            try:
                f=Path(path);key=hashlib.sha256((path+str(f.stat().st_mtime_ns)).encode()).hexdigest()[:24]
                folder=ROOT/"thumbs";folder.mkdir(exist_ok=True);out=folder/(key+".png")
                if not out.is_file():
                    ff=profiles.ffmpeg_path(self.engines)
                    if not ff:raise OSError("需要 FFmpeg 生成缩略图")
                    r=subprocess.run([str(ff),"-hide_banner","-loglevel","error","-y","-ss","1","-i",path,"-an","-sn","-vf","scale=160:90:force_original_aspect_ratio=increase,crop=160:90","-frames:v","1",str(out)],capture_output=True,timeout=15,**quiet_args())
                    if r.returncode or not out.is_file():raise OSError("缩略图不可用")
                self.thumb_results.put((path,str(out)))
            except Exception:self.thumb_results.put((path,None))
        threading.Thread(target=extract,daemon=True).start()
    def thumb_dispatch(self):
        changed=False
        try:
            while True:
                path,out=self.thumb_results.get_nowait()
                if out:
                    try:self.thumb_images[path]=tk.PhotoImage(file=out);changed=True
                    except tk.TclError:pass
        except queue.Empty:pass
        if changed and self.page=="home":self.render_hero()
        self.root.after(250,self.thumb_dispatch)
    def hero_click(self,e):
        ids=self.hero.find_withtag("current")
        if ids:
            tags=self.hero.gettags(ids[0])
            if "open" in tags:self.add_files()
            elif "wall" in tags:self.next_wall()
            elif "all" in tags:self.show("library")
            elif "folder" in tags:self.add_folder()
            elif "addwall" in tags:self.add_walls()
            else:
                for tag in tags:
                    if tag.startswith("media"):
                        paths=self.records[-4:][::-1]
                        i=int(tag[5:])
                        if i<len(paths):self.play(paths[i])
                        break
    def add_records(self,paths):
        added=0
        for p in paths:
            x=str(Path(p))
            if Path(x).is_file() and Path(x).suffix.lower() in VIDEO_EXT and x not in self.records:self.records.append(x);added+=1
        self.persist();self.refresh();self.notify(f"片库已添加 {added} 部影片")
    def add_files(self):
        ps=filedialog.askopenfilenames(title="打开影片",filetypes=[("视频文件","*.mp4 *.mkv *.mov *.webm *.avi *.m4v *.ts *.m2ts *.flv *.wmv"),("全部","*.*")])
        if ps:self.add_records(ps);self.play(ps[0])
    def add_folder(self):
        p=filedialog.askdirectory(title="添加本地文件夹（扫描视频文件）")
        if p:
            paths=[]
            for root,dirs,fs in os.walk(p):
                paths.extend(str(Path(root)/f) for f in fs if Path(f).suffix.lower() in VIDEO_EXT)
                if len(paths)>=5000:break
            self.add_records(sorted(paths)[:5000]); self.show("library")
    def refresh_list(self):
        self.filtered=[p for p in self.records if self.search.get().casefold() in Path(p).name.casefold()]
        self.liblist.delete(0,tk.END)
        for i,p in enumerate(self.filtered,1):
            f=Path(p); self.liblist.insert(tk.END,f"  {i:02d}    ▷    {f.stem}     · {f.suffix[1:].upper()}"+(f"   ·  续播 {duration(self.positions[p])}" if self.positions.get(p,0)>=2 else ""))
    def refresh(self):
        self.refresh_list()
        if hasattr(self,"thumb_images") and self.page=="home":self.render_hero()
        for ch in self.home_cards.winfo_children():ch.destroy()
        if not self.records:
            empty=tk.Frame(self.home_cards,bg=PANEL);empty.pack(fill="both",expand=True,pady=4)
            self.label(empty,"片库还是空的",16,TEXT,bg=PANEL,bold=True).pack(pady=(25,6))
            self.label(empty,"添加本地电影、剧集或动漫，开始你的私人放映室。",11,SUB,bg=PANEL).pack(pady=(0,10))
            self.button(empty,"添加本地文件",self.add_files,bg=PANEL2,fg=ACCENT).pack()
            return
        for i,p in enumerate(self.records[-4:][::-1]):
            f=Path(p); card=tk.Frame(self.home_cards,bg=PANEL);card.grid(row=0,column=i,sticky="nsew",padx=(0,10),pady=4);self.home_cards.grid_columnconfigure(i,weight=1,uniform="cards")
            thumb=tk.Canvas(card,height=102,bg=PANEL2,highlightthickness=0);thumb.pack(fill="x")
            thumb.create_text(16,14,text=f"{f.suffix[1:].upper()}   • LOCAL",anchor="nw",fill=ACCENT,font=(FONT,10,"bold"));thumb.create_text(75,60,text="▷",fill="#81dbd3",font=(FONT,27));thumb.bind("<Button-1>",lambda e,x=p:self.play(x))
            self.label(card,f.stem[:25],12,TEXT,bg=PANEL,bold=True,anchor="w").pack(fill="x",padx=10,pady=(12,3))
            self.button(card,"播放",lambda x=p:self.play(x),bg=PANEL,fg=ACCENT,anchor="w").pack(fill="x",padx=0)
    def remove_selected(self):
        s=self.liblist.curselection()
        if s:
            p=self.filtered[s[0]];self.records.remove(p);self.positions.pop(p,None);self.persist();self.refresh();self.notify("已移出片库；原文件未删除")
    def play_selected(self):
        s=self.liblist.curselection()
        if s:self.play(self.filtered[s[0]])
    def active(self):
        return self.engines.get(self.engine,{})
    def playback_wid(self):
        return None if self.engine=="dlss" else self.video.winfo_id()
    def raise_native(self):
        if self.engine!="dlss" or not self.mpv.proc:return
        try:
            from ctypes import wintypes as W
            u=ctypes.windll.user32;pid=self.mpv.proc.pid;matches=[]
            cbtype=ctypes.WINFUNCTYPE(W.BOOL,W.HWND,W.LPARAM)
            @cbtype
            def cb(hwnd,lp):
                got=W.DWORD()
                u.GetWindowThreadProcessId(hwnd,ctypes.byref(got))
                if got.value==pid and u.IsWindowVisible(hwnd) and u.GetWindowTextLengthW(hwnd)>0:matches.append(hwnd)
                return True
            u.EnumWindows(cb,0)
            if matches:u.ShowWindow(matches[0],9);u.SetForegroundWindow(matches[0])
        except Exception:self.notify("请从任务栏打开 MPV 窗口")
    def refresh_engine_ui(self):
        e=self.active();self.exe=Path(e.get("exe","mpv.exe"));self.engine_var.set(ENGINE_NAMES[self.engine])
        self.engine_side.configure(text=ENGINE_NAMES[self.engine])
        self.engine_label.configure(text=str(self.exe) if e else "尚未配置引擎，请选择现有 MPV")
        self.engine_combo.configure(values=[ENGINE_NAMES[x] for x in self.engines],state="readonly" if self.engines and not self.switching else "disabled")
        self.preset_combo.pack_forget();self.vfg_btn.pack_forget();self.dlss_btn.pack_forget();self.neural_label.pack_forget()
        if e.get("enhancements"):
            self.preset_combo.pack(side="left",padx=4); self.preset_combo.configure(state="readonly")
            if e.get("vfg"): self.vfg_btn.pack(side="left",padx=6)
        elif e.get("dlss_hud"):
            self.dlss_btn.pack(side="left",padx=4);self.neural_label.pack(side="left",padx=5)
        self.info.configure(text="等待片源")
        if self.engine=="dlss":self.native_panel.pack(fill="both",expand=True)
        else:self.native_panel.pack_forget()
    def pick_engine(self):
        p=filedialog.askopenfilename(title="选择现有 mpv.exe",filetypes=[("mpv","mpv.exe")])
        if p:
            if self.mpv.proc and self.mpv.proc.poll() is None:
                self.notify("请先退出播放，再绑定新引擎");return
            try:self.engines.update(profiles.standalone(p));self.engine="standard";self.refresh_engine_ui();self.persist();self.notify("已绑定标准 MPV")
            except Exception as exc:self.notify(str(exc))
    def import_dual(self):
        if self.importing:return
        if self.mpv.proc and self.mpv.proc.poll() is None:self.notify("请先结束播放，再导入双引擎");return
        p=filedialog.askdirectory(title="选择包含 mpv.lite 与 mpv-dlss5 的本地目录")
        if not p:return
        if not messagebox.askyesno("导入双引擎","将 MPV 双引擎及相关本地组件复制到独立 runtime 目录，可能占用数 GB 磁盘。不会修改原播放器。继续？"):return
        self.importing=True;self.notify("正在复制现有双引擎，请稍候…")
        def worker():
            try:result=profiles.clone_dual(p);error=None
            except Exception as ex:result=None;error=str(ex)
            self.root.after(0,lambda:self.finish_import(result,error))
        threading.Thread(target=worker,daemon=True).start()
    def finish_import(self,result,error):
        self.importing=False
        if error:self.notify("导入失败："+error);messagebox.showerror("导入失败",error);return
        self.engines.update(result);self.engine="lite";self.refresh_engine_ui();self.persist();self.notify("双引擎已导入")
    def cycle_engine(self):
        if "lite" in self.engines and "dlss" in self.engines:self.switch_engine("dlss" if self.engine=="lite" else "lite")
        else:self.notify("尚未导入双引擎")
    def select_engine(self):
        key=next((k for k,v in ENGINE_NAMES.items() if v==self.engine_var.get()),self.engine)
        self.switch_engine(key)
    def switch_engine(self,target):
        if target not in self.engines or target==self.engine or self.switching:return
        if not self.mpv.proc or self.mpv.proc.poll() is not None or not self.current:
            self.engine=target;self.refresh_engine_ui();self.persist();return
        self.switching=True;self.engine_combo.configure(state="disabled");self.notify("正在保存播放状态并切换引擎…")
        keys=["path","time-pos","duration","pause","volume","speed","mute","sid","aid","sub-delay","audio-delay","track-list"]
        if not self.mpv.query(keys,lambda r:self.handoff(target,keys,r)):
            self.switching=False;self.refresh_engine_ui()
    def handoff(self,target,keys,answers):
        if not isinstance(answers,list):
            self.switching=False;self.refresh_engine_ui();self.notify("无法读取播放状态，已取消切换");return
        d={k:v.get("data") for k,v in zip(keys,answers)}
        if not isinstance(d.get("time-pos"),(int,float)) or not d.get("path"):
            self.switching=False;self.refresh_engine_ui();self.notify("当前没有可切换的片源");return
        d["old_engine"]=self.engine;d["current"]=self.current;self.restore_pending=d
        self.remember_position();self.open_handoff(target,d)
    def open_handoff(self,target,d):
        self.mpv.close_process(); self.polling=False
        self.engine=target; self.lastvals={};self.last_bridge=0;self.refresh_engine_ui()
        self.show("player");self.root.update_idletasks()
        try:
            self.mpv.start(self.exe,Path(self.active()["config"]),self.playback_wid(),d["current"],d)
        except Exception as ex:
            self.handoff_error(str(ex));return
        self.handoff_deadline=time.monotonic()+16
        self.root.after(500,self.verify_handoff)
    def verify_handoff(self):
        if not self.restore_pending:return
        if not self.mpv.proc or self.mpv.proc.poll() is not None:self.handoff_error("目标引擎启动失败");return
        if time.monotonic()>self.handoff_deadline:self.handoff_error("未在时限内得到目标引擎画面与位置");return
        self.mpv.query(["time-pos","video-out-params","pause","volume","speed"],self.check_handoff)
    def check_handoff(self,r):
        d=self.restore_pending
        if not d:return
        if not isinstance(r,list) or r[0].get("data") is None or not r[1].get("data"):
            self.root.after(400,self.verify_handoff);return
        pos=r[0]["data"];wanted=d["time-pos"]
        if abs(pos-wanted)>.45:
            self.cmd("seek",wanted,"absolute","exact");self.root.after(500,self.verify_handoff);return
        for tr in d.get("track-list") or []:
            f=tr.get("external-filename")
            if f and tr.get("type") in ("audio","sub") and Path(f).is_file():
                self.cmd(tr["type"]+"-add",f,"select" if tr.get("selected") else "auto")
        for k in ("sid","aid","sub-delay","audio-delay","volume","speed","mute","pause"):
            if d.get(k) is not None:self.cmd("set_property",k,d[k])
        self.volume.set(round(d.get("volume") or 0));self.speed_var.set(f"{float(d.get('speed') or 1):.2f}")
        self.restore_pending=None;self.switching=False;self.refresh_engine_ui();self.apply_preset();self.persist()
        self.notify("已切换 · "+ENGINE_NAMES[self.engine]+" · 保留播放位置与状态")
        if self.engine=="dlss":self.root.after(400,self.raise_native)
    def handoff_error(self,reason):
        d=self.restore_pending
        if d and self.engine!=d["old_engine"]:
            self.notify("目标引擎失败，正在返回原引擎："+reason)
            self.open_handoff(d["old_engine"],d);return
        self.restore_pending=None;self.switching=False;self.refresh_engine_ui();self.notify("无法恢复播放："+reason)
    def play(self,path):
        if self.switching:self.notify("引擎切换中，请稍候");return
        if not self.active():
            self.show("settings");self.notify("先绑定 MPV 或导入双引擎目录");return
        self.remember_position();self.current=str(path);self.show("player");self.nowtitle.configure(text=Path(path).name); self.root.update_idletasks()
        try:
            self.mpv.start(self.exe,Path(self.active()["config"]),self.playback_wid(),path)
            self.notify("正在打开影片…");self.lastvals={}
            self.root.after(1400,self.on_opened)
        except Exception as exc:self.notify(f"无法启动 MPV：{exc}")
    def on_opened(self):
        if self.switching:return
        self.apply_preset()
        self.cmd("set_property","volume",float(self.volume.get()))
        self.cmd("set_property","speed",float(self.speed_var.get()))
        pos=self.positions.get(self.current,0)
        if isinstance(pos,(int,float)) and pos>=2:self.cmd("seek",float(pos),"absolute","exact")
    def remember_position(self):
        if self.current:
            t,d=self.lastvals.get("time-pos"),self.lastvals.get("duration")
            if isinstance(t,(int,float)) and isinstance(d,(int,float)):
                self.positions[self.current]=round(t,2) if t<d-3 else 0
    def cmd(self,*args):return self.mpv.send(list(args))
    def apply_preset(self):
        self.persist()
        if not self.active().get("enhancements"):return
        if PRESETS[self.preset.get()]=="VSR":self.cmd("script-message","vsr_mode","on")
        else:
            self.cmd("script-message","vsr_mode","off")
            self.cmd("script-message","use_shader",PRESETS[self.preset.get()])
        self.notify("已选择 "+self.preset.get()+"  ·  实际启用状态见右侧")
    def toggle_vfg(self):
        if not self.active().get("vfg"):return
        if not self.mpv.proc or self.mpv.proc.poll() is not None:self.notify("先打开影片再启用插帧");return
        self.vfg.set(not self.vfg.get());self.cmd("script-message","vfg","auto" if self.vfg.get() else "off")
        if not self.vfg.get():self.root.after(900,self.apply_preset)
        self.vfg_btn.configure(text="AI 补帧 · "+("自动" if self.vfg.get() else "关"))
    def toggle_dlss_vsr(self):
        if self.engine=="dlss" and self.active().get("dlss_hud"):
            self.cmd("script-message","vsr_toggle_hud")
    def toggle(self):self.cmd("cycle","pause")
    def space(self,e):
        if self.page=="player" and not isinstance(e.widget,tk.Entry):self.toggle();return "break"
    def relative(self,sec):self.cmd("seek",sec,"relative")
    def seek(self,e):
        d=self.lastvals.get("duration")
        if d:self.cmd("seek",float(d)*self.slider.get()/1000,"absolute","exact")
        self.dragging=False
    def set_volume(self,v):
        if hasattr(self,"mpv"):self.cmd("set_property","volume",float(v))
    def fullscreen(self):
        if self.engine=="dlss":self.cmd("cycle","fullscreen");return
        self.full=not self.full;self.root.attributes("-fullscreen",self.full)
    def exit_full(self):
        self.full=False;self.root.attributes("-fullscreen",False)
    def poll(self):
        props=["time-pos","duration","pause","container-fps","estimated-vf-fps","frame-drop-count","video-params/w","video-params/h","vf","user-data/vfg-mode","user-data/vfg-note","user-data/nv-vsr","glsl-shaders","speed","volume","user-data/aurora-switch-request"]
        if not self.polling and self.mpv.query(props,lambda r:self.update_status(props,r)):self.polling=True
        elif self.mpv.proc and self.mpv.proc.poll() is not None:self.info.configure(text="播放引擎已退出")
        self.root.after(850,self.poll)
    def update_status(self,props,r):
        self.polling=False
        if not isinstance(r,list):
            if not self.switching:self.notify("引擎连接失败："+r.get("error","未知错误"))
            return
        v={p:x.get("data") for p,x in zip(props,r)};self.lastvals=v
        bridge=v.get("user-data/aurora-switch-request") or 0
        if bridge!=self.last_bridge:
            self.last_bridge=bridge
            if not self.switching:self.cycle_engine()
        if self.switching:return
        if isinstance(v.get("speed"),(int,float)):self.speed_var.set(f"{v['speed']:.2f}")
        t,d=v.get("time-pos"),v.get("duration")
        if d and t is not None:
            self.time_label.configure(text=duration(t)+" / "+duration(d))
            if not self.dragging:self.slider.set(t/d*1000)
        self.play_btn.configure(text="▷ 播放" if v.get("pause") else "Ⅱ 暂停")
        filt=[f.get("label","") for f in v.get("vf") or [] if f.get("enabled",True)]
        mode=v.get("user-data/vfg-mode");self.vfg.set(mode not in (None,"off"))
        self.vfg_btn.configure(text="AI 补帧 · "+("自动" if self.vfg.get() else "关"))
        fps=v.get("estimated-vf-fps") or v.get("container-fps") or 0
        status=f"{v.get('video-params/w') or '–'}×{v.get('video-params/h') or '–'}  ·  {fps:.1f} fps  ·  掉帧 {v.get('frame-drop-count') or 0}"
        if "NVvsr" in filt:status+="  ·  RTX VSR ON"
        elif v.get("user-data/nv-vsr"):status+="  ·  RTX 待机"
        if self.engine=="dlss":
            req=profiles.read_neural(self.active());self.neural_label.configure(text="F6 · 配置"+("开" if req is True else "关" if req is False else "未知"))
            self.dlss_btn.configure(text="RTX VSR · "+("开" if "NVvsr" in filt else "关/待机"))
        elif self.vfg.get() and not v.get("glsl-shaders"):
            status+="  ·  增强暂挂"
        self.info.configure(text=status)
        if t is not None:self.notify("正在播放 · "+Path(self.current).name if not v.get("pause") else "已暂停 · "+Path(self.current).name)
    def close(self):
        self.remember_position();self.persist()
        try:self.mpv.stop()
        finally:self.root.destroy()

if __name__=="__main__":
    root=tk.Tk(); app=App(root)
    if len(sys.argv)>1 and sys.argv[1]!="--selftest":
        app.add_records(sys.argv[1:]);root.after(300,lambda:app.play(sys.argv[1]))
    root.mainloop()
