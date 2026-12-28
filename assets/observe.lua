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
    mp.add_forced_key_binding(key, "aurora-"..action.."-"..key, function() post(action) end)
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
if os.getenv("AURORA_NEURAL") ~= "1" then
    binding("F5","audio-delay-down")
    binding("F6","audio-delay-up")
end
binding("F7","audio-prev")
binding("F8","audio-next")
binding("F9","playlist")
binding("Shift+F9","manage")
binding("F10","screenshot")
binding("Alt+ENTER","full")
binding("Alt+7","status")
binding("Ctrl+q","open")
binding("Ctrl+O","append")
binding("Alt+h","hdr")
binding("Ctrl+Alt+v","status")
binding("Ctrl+Alt+1","anime-no-deband")
binding("Ctrl+Alt+2","vsr-no-deband")
binding("Ctrl+Alt+3","vsr-deband")
binding("Ctrl+Alt+4","original")
binding("Ctrl+`","original")
binding("Ctrl+4","manual-film")
binding("Ctrl+7","manual-art")
binding("Ctrl+1","shader-1")
binding("Ctrl+2","shader-2")
binding("Ctrl+3","shader-3")
binding("Ctrl+5","shader-5")
binding("Ctrl+6","shader-6")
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
-- The player disables weak default input bindings. The OSC installs its
-- own, higher-priority mouse section only inside the visible controls.
binding("MBTN_LEFT_DBL","double")
binding("MBTN_LEFT","click")
binding("MBTN_RIGHT","panel")
binding("WHEEL_UP","wheelup")
binding("WHEEL_DOWN","wheeldown")
mp.register_script_message("aurora-full", function() post("full") end)
mp.register_script_message("aurora-play", function() post("pause") end)
mp.register_script_message("aurora-status-toggle", function() post("status") end)
mp.register_script_message("aurora-prev", function() post("playlist-prev") end)
mp.register_script_message("aurora-next", function() post("playlist-next") end)
mp.register_script_message("aurora-menu", function() post("actions") end)
if not native then
    mp.register_script_message("aurora-viewport", function(mode)
        local full = mode == "full"
        mp.set_property_bool("fullscreen", full)
        mp.commandv("script-message-to","osc","osc-visibility",full and "auto" or "never","silent")
        mp.set_property_bool("user-data/aurora-full",full)
    end)
end
mp.register_script_message("switch-engine", function() post("switch") end)
mp.register_script_message("aurora-choose", function(raw)
    local menu = require("mp.utils").parse_json(raw)
    if not menu or type(menu.items) ~= "table" or #menu.items == 0 then return end
    mp.commandv("script-message-to","osc","osc-hide")
    require("mp.input").select({
        prompt = menu.prompt, items = menu.items, default_item = menu.selected,
        submit = function(i) post("choice:" .. menu.id .. ":" .. i) end,
    })
end)
mp.register_script_message("aurora-daily", function(action) post(action) end)
-- Dedicated ASS layer survives embedded/native fullscreen and does not replace the OSC.
-- Presentation only: a translucent panel with a label column. The text itself
-- is produced by the host from measured renderer state and is not altered here.
local assdraw = require "mp.assdraw"
local overlay = mp.create_osd_overlay("ass-events")
overlay.res_x, overlay.res_y = 1280, 720
overlay.z = 100
local measure = mp.create_osd_overlay("ass-events")
measure.res_x, measure.res_y = 1280, 720
measure.hidden, measure.compute_bounds = true, true
-- ASS colours are &HBBGGRR&.
local FONT = "\\fnMicrosoft YaHei UI\\bord0\\shad0\\blur0\\q2"
local DIM, TEXT, ACCENT, WARN = "&HBDA592&", "&HFBF4EE&", "&HCEED80&", "&H6CC6FF&"
local X, Y, PAD, LINE, SIZE, LABEL = 20, 18, 14, 22, 15, 96
local function rows(text)
    local out = {}
    for raw in (text .. "\n"):gmatch("(.-)\n") do
        -- The input is generated renderer metrics, nevertheless neutralise ASS syntax.
        local line = raw:gsub("[{}\\]", " "):gsub("\r", "")
        if line:find("%S") then out[#out+1] = line end
    end
    return out
end
local function inline(value, base)
    -- Secondary labels inside a row ("    显示  ", "    GPU ") are dimmed.
    return (value:gsub("(%s%s%s+)([^%s%d][^%s]*)(%s)", "%1{\\1c" .. DIM .. "}%2{\\1c" .. base .. "}%3"))
end
local function panel(lines)
    local ass = assdraw.ass_new()
    local y, widest = Y + PAD, 0
    for i, line in ipairs(lines) do
        ass:new_event(); ass:an(7); ass:pos(X + PAD, y)
        if i == 1 then
            local title, hint = line:match("^(.-)%s+(%[.*%])%s*$")
            ass:append("{" .. FONT .. "\\fs" .. (SIZE + 1) .. "\\b1\\1c" .. TEXT .. "}" .. (title or line))
            if hint then ass:append("{\\b0\\fs" .. (SIZE - 2) .. "\\1c" .. DIM .. "}    " .. hint) end
            widest = math.max(widest, #line * SIZE * .42)
            y = y + LINE + 8
        else
            local label, value = line:match("^(%S+)%s%s+(.*)$")
            if not label then label, value = "", line end
            local tone, mark = TEXT, DIM
            if label == "算法实况" then tone = ACCENT end
            if label == "掉帧" then
                local out, dec = value:match("输出 (%d+) / 解码 (%d+)")
                if (tonumber(out) or 0) > 0 or (tonumber(dec) or 0) > 0 then mark = WARN end
            end
            ass:append("{" .. FONT .. "\\fs" .. SIZE .. "\\1c" .. mark .. "}" .. label)
            ass:new_event(); ass:an(7); ass:pos(X + PAD + LABEL, y)
            ass:append("{" .. FONT .. "\\fs" .. SIZE .. "\\1c" .. tone .. "}" .. inline(value, tone))
            widest = math.max(widest, LABEL + #value * SIZE * .42)
            y = y + LINE
        end
    end
    measure.data = ass.text
    local bounds = measure:update()
    local w = (bounds and bounds.x1) and (bounds.x1 - X + PAD) or (widest + PAD * 2)
    local h = y - LINE + SIZE * 1.4 - Y + PAD
    w = math.min(w, overlay.res_x - X * 2)
    local box = assdraw.ass_new()
    box:new_event(); box:an(7); box:pos(0, 0)
    box:append("{\\bord1\\shad0\\blur0\\1c&H20140B&\\1a&H30&\\3c&H523B2A&\\3a&H50&}")
    box:draw_start(); box:round_rect_cw(X, Y, X + w, Y + h, 10, 10); box:draw_stop()
    box:new_event(); box:an(7); box:pos(0, 0)
    box:append("{\\bord0\\shad0\\blur0\\1c&H523B2A&\\1a&H20&}")
    box:draw_start(); box:rect_cw(X + PAD, Y + PAD + LINE + 2, X + w - PAD, Y + PAD + LINE + 3); box:draw_stop()
    return box.text .. "\n" .. ass.text
end
local function status(text)
    if not text or text == "" then
        overlay:remove()
        mp.set_property_native("user-data/aurora-status-visible",false)
        return
    end
    local lines = rows(text)
    if #lines == 0 then return status("") end
    overlay.data = panel(lines)
    overlay:update()
    mp.set_property_native("user-data/aurora-status-visible",true)
end
mp.register_script_message("aurora-status", status)
mp.register_event("shutdown", function() overlay:remove(); measure:remove() end)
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
        if desc:find("Adaptive_sharpen_lite_RT",1,true) then active.local_shader=1 end
        if desc:find("Anime4K",1,true) and desc:find("Depth-to-Space",1,true) then active.local_shader=2 end
        if desc:find("CuNNy",1,true) and desc:find("out-shuffle",1,true) then active.local_shader=3 end
        if desc:find("nnedi3",1,true) and desc:find("double_x",1,true) then active.local_shader=5 end
        if desc:find("ravu_r2",1,true) and desc:find("step2",1,true) then active.local_shader=6 end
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
