-- SPDX-License-Identifier: GPL-3.0-or-later
-- Observations and input only. The C# policy is the sole owner of filters.
local mp = require "mp"
local native = os.getenv("AURORA_NATIVE") == "1"
local count, last, serial, seek = 0, nil, 0, 0
mp.observe_property("time-pos", "number", function(_, v)
    if v and v ~= last and not mp.get_property_bool("pause") then count = count + 1 end
    last = v
end)
mp.register_event("seek", function() seek = seek + 1 end)
local recent = {}
local function post(action)
    serial = serial + 1
    recent[#recent+1] = {id=serial, action=action}
    if #recent > 32 then table.remove(recent,1) end
    mp.set_property_native("user-data/aurora-key", {id=serial, action=action, events=recent})
end
local function binding(key, action)
    mp.add_forced_key_binding(key, "aurora-"..action, function() post(action) end)
end
binding("Alt+6","switch")
binding("Alt+5","motion")
binding("Alt+v","rtx")
binding("Ctrl+8","anime")
binding("Ctrl+9","classic")
binding("Ctrl+0","film")
binding("Ctrl+o","open")
binding("Ctrl+l","network")
binding("SPACE","pause")
binding("RIGHT","forward")
binding("LEFT","back")
binding("UP","louder")
binding("DOWN","quieter")
binding("m","mute")
binding("TAB","status")
binding("F1","sub-delay-down")
binding("F2","sub-delay-up")
binding("F3","sub-prev")
binding("F4","sub-next")
binding("F5","audio-delay-down")
binding("F6","audio-delay-up")
binding("F7","audio-prev")
binding("F8","audio-next")
binding("F10","screenshot")
binding("F11","full")
binding("F12","sub-visible")
binding("Ctrl+Shift+LEFT","chapter-prev")
binding("Ctrl+Shift+RIGHT","chapter-next")
binding("Shift+LEFT","seek-short-back")
binding("Shift+RIGHT","seek-short-forward")
binding("[","playlist-prev")
binding("]","playlist-next")
binding(".","frame-next")
binding(",","frame-prev")
binding("L","ab-loop")
binding("f","full")
binding("ESC","escape")
binding("ENTER","enter")
if not native then
    binding("MBTN_LEFT_DBL","double")
    binding("MBTN_LEFT","click")
    binding("MBTN_RIGHT","panel")
    binding("WHEEL_UP","wheelup")
    binding("WHEEL_DOWN","wheeldown")
end
mp.register_script_message("switch-engine", function() post("switch") end)
-- Dedicated ASS layer survives embedded/native fullscreen and does not replace the OSC.
local overlay = mp.create_osd_overlay("ass-events")
overlay.res_x, overlay.res_y = 1280, 720
overlay.z = 100
local function status(text)
    if not text or text == "" then
        overlay:remove()
        mp.set_property_native("user-data/aurora-status-visible",false)
        return
    end
    -- The input is generated renderer metrics, nevertheless neutralise ASS syntax.
    text = text:gsub("[{}\\]", " "):gsub("\r",""):gsub("\n","\\N")
    overlay.data = "{\\an7\\pos(20,18)\\fnMicrosoft YaHei UI\\fs21\\bord3\\shad1\\1c&HFFFFFF&\\3c&H101820&}" .. text
    overlay:update()
    mp.set_property_native("user-data/aurora-status-visible",true)
end
mp.register_script_message("aurora-status", status)
mp.register_event("shutdown", function() overlay:remove() end)
-- Track new GPU timing samples for the first fresh-frame pass. mpv retains a
-- rolling window (up to 256 entries). A reset or an ambiguous match invalidates
-- the interval. Redraws, filter fps and monitor refresh are separate quantities.
local previous, description, epoch, total = nil, nil, 0, 0
local function frames(pass)
    local now = pass and pass.samples
    if not now or #now == 0 then previous = nil; return nil end
    local overlap = 0
    if previous and description == pass.desc then
        for n=math.min(#previous,#now),1,-1 do
            if previous[#previous-n+1] == now[1] then
                local ok = true
                for j=2,n do
                    if previous[#previous-n+j] ~= now[j] then ok=false; break end
                end
                if ok then overlap=n; break end
            end
        end
    end
    if overlap == 0 or (overlap < 4 and #previous > 8) then
        epoch, total = epoch + 1, 0
    else
        total = total + #now - overlap
    end
    description, previous = pass.desc, now
    return total
end
local function collect()
    local active = {}
    local passes = mp.get_property_native("vo-passes") or {}
    local nanos = 0
    for _, p in ipairs(passes.fresh or {}) do
        local desc = p.desc or ""
        nanos = nanos + (p.last or 0)
        if desc:find("ArtCNN",1,true) and desc:find("Depth-To-Space",1,true) then
            active.art = (desc:find("C4F16",1,true) and "light") or
                         (desc:find("C4F32 DS",1,true) and "classic") or (desc:find("C4F32 DN",1,true) and "clean") or "art"
        end
        if desc:find("sub%-pixel convolution") then active.film = true end
        if desc:find("Chroma From Luma",1,true) then active.cfl = true end
        if desc:find("SSimDownscaler",1,true) then active.ssim = true end
        if desc:find("Aurora detail",1,true) then active.detail = true end
    end
    active.frames = frames((passes.fresh or {})[1])
    active.epoch, active.at = epoch, mp.get_time()
    active.pts,active.seeks,active.gpu_ms = count,seek,nanos/1000000
    mp.set_property_native("user-data/aurora-render",active)
end
mp.add_periodic_timer(0.45,collect)



-- Only collect summary statistics, before video filters. No image ever leaves mpv.
local function analyse()
    local image = mp.command_native({"screenshot-raw", "video", "bgr0"})
    if not image or not image.data or not image.w or image.w < 64 or image.h < 64 then return nil end
    local pix, stride, w, h = image.data, image.stride, image.w, image.h
    if type(pix) ~= "string" or stride < w*4 or #pix < stride*h then return nil end
    local function luma(i)
        local b,g,r = string.byte(pix,i,i+2)
        return (b*29+g*150+r*77)/256
    end
    local function ratio(a,b) return math.floor(a*10000/math.max(1,b)+.5)/10000 end
    local n, useful, flat, soft, mid, hard, ridge, fine, dark = 0,0,0,0,0,0,0,0,0
    local low,high,palette,colors=255,0,{},0
    local step = math.max(2,math.floor(math.sqrt(w*h/6600)))
    local bx,by=math.max(4,math.floor(.035*w)),math.max(4,math.floor(.05*h))
    for y=by,h-by-1,step do
        for x=bx,w-bx-1,step do
            local i=y*stride+x*4+1
            local c=luma(i)
            n=n+1
            local a,b,d,e=luma(i-8),luma(i+8),luma(i-2*stride),luma(i+2*stride)
            local lo,hi=math.min(a,b,c,d,e),math.max(a,b,c,d,e)
            local span=hi-lo
            if c<18 then dark=dark+1 end
            if (c>12 and c<246) or span>18 then
                useful=useful+1
                low,high=math.min(low,c),math.max(high,c)
                if span<=3.25 then flat=flat+1 end
                if span<=6 then soft=soft+1 end
                if span>6 and span<32 then mid=mid+1 end
                if span>=48 then hard=hard+1 end
                if math.min(a,b)-c>28 or math.min(d,e)-c>28 then ridge=ridge+1 end
                if math.abs(c-.25*(a+b+d+e))>2 and span<32 then fine=fine+1 end
                local blue,green,red=string.byte(pix,i,i+2)
                local key=math.floor(blue/16)+16*math.floor(green/16)+256*math.floor(red/16)
                if not palette[key] then colors=colors+1;palette[key]=true end
            end
        end
    end
    return {w=w,h=h,pts=mp.get_property_number("time-pos",-1),useful=ratio(useful,n),
        flat=ratio(flat,useful),soft=ratio(soft,useful),mid=ratio(mid,useful),hard=ratio(hard,useful),
        ridge=ratio(ridge,useful),fine=ratio(fine,useful),dark=ratio(dark,n),palette=colors,range=math.floor(high-low)}
end
local function analyse_request()
    local ok,result=pcall(analyse)
    mp.set_property_native("user-data/aurora-content",(ok and result) or {unavailable=true})
end
mp.register_script_message("aurora-analyse",analyse_request)
