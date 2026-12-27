-- SPDX-License-Identifier: GPL-3.0-or-later
-- Native OSC provides layout and hover time. Decode just one small frame
-- after a dwell, never seek the active decoder or fetch a captured stream.
local mp = require "mp"
local utils = require "mp.utils"
local exe = os.getenv("AURORA_PREVIEW_EXE")
local base = os.getenv("AURORA_STATS")
if not exe or not base or os.getenv("AURORA_REMOTE") == "1" then return end
local file = base .. ".bgra"
local overlay, busy, timer, watchdog, pending, enabled = false, nil, nil, nil, nil, true
local previous_margin,adjusted_margin
local function clear()
    if timer then timer:kill(); timer=nil end
    if overlay then
        mp.commandv("overlay-remove",61)
        if adjusted_margin and mp.get_property_number("sub-margin-y-offset")==adjusted_margin then
            mp.set_property_number("sub-margin-y-offset",previous_margin)
        end
        previous_margin,adjusted_margin=nil,nil
        overlay=false
        mp.set_property_native("user-data/aurora-preview",nil)
    end
end
local launch
local function schedule()
    if not pending or busy or not enabled then return end
    if timer then timer:kill() end
    timer=mp.add_timeout(.18,launch)
end
launch=function()
    timer=nil
    local r=pending
    local source=mp.get_property("path")
    if not r or busy or not source or not source:match("^%a:[/\\]") or
        not mp.get_property_bool("seekable") or not r.w or not r.h or
        r.w<2 or r.h<2 or r.w>512 or r.h>512 or not r["hover-sec"] then return end
    local sec=math.max(0,math.min(r["hover-sec"],mp.get_property_number("duration",1)-.12))
    local args={exe,"--no-config","--load-scripts=no","--no-ytdl","--no-osc","--no-audio","--no-sub",
        "--no-terminal","--no-input-terminal","--no-resume-playback","--no-save-position-on-quit",
        "--no-autoload-files","--no-load-unsafe-playlists","--no-ordered-chapters","--access-references=no",
        "--player-operation-mode=cplayer","--hwdec=no","--vd-lavc-threads=2","--frames=1",
        "--start="..string.format("%.3f",sec),"--video-rotate="..mp.get_property("video-rotate","0"),
        "--vf=lavfi=[scale="..r.w..":"..r.h..":flags=bilinear,format=bgra]",
        "--ovc=rawvideo","--of=rawvideo","--o="..file,"--",source}
    os.remove(file)
    busy=mp.command_native_async({name="subprocess",args=args,playback_only=true,
        capture_stdout=true,capture_stderr=true,capture_size=4096},function(ok,res)
        if watchdog then watchdog:kill();watchdog=nil end
        busy=nil
        local info=utils.file_info(file)
        if ok and res and res.status==0 and pending==r and enabled and
           info and info.size==r.w*r.h*4 and not mp.get_property_bool("user-data/mpv/console/open") then
            local _,err=mp.command_native({name="overlay-add",id=61,x=r.x,y=r.y,file=file,
                offset=0,fmt="bgra",w=r.w,h=r.h,stride=r.w*4})
            if not err then
                overlay=true
                local height=mp.get_property_number("osd-dimensions/h",0)
                previous_margin=mp.get_property_number("sub-margin-y-offset",0)
                if height>0 then
                    adjusted_margin=math.max(previous_margin,math.ceil((height-r.y+6)*720/height))
                    mp.set_property_number("sub-margin-y-offset",adjusted_margin)
                end
                mp.set_property_native("user-data/aurora-preview",{w=r.w,h=r.h,sec=sec})
            else
                mp.msg.warn("Preview overlay unavailable")
            end
        elseif pending==r and (not ok or not res or res.status~=0) then
            mp.msg.warn("Local preview unavailable")
        end
        os.remove(file)
        if pending~=r then schedule() end
    end)
    watchdog=mp.add_timeout(5,function() if busy then mp.abort_async_command(busy) end end)
end
mp.observe_property("user-data/osc/draw-preview","native",function(_,r)
    pending=r; clear(); schedule()
end)
mp.observe_property("user-data/mpv/console/open","bool",function(_,open)
    if open then clear() elseif pending then schedule() end
end)
mp.add_forced_key_binding("T","preview",function()
    enabled=not enabled
    clear();schedule()
    mp.osd_message(enabled and "本地缩略图   开" or "本地缩略图   关")
end)
mp.register_event("shutdown", function()
    pending=nil;clear()
    if busy then mp.abort_async_command(busy) end
    os.remove(file)
end)
