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
local function post(action)
    serial = serial + 1
    mp.set_property_native("user-data/aurora-key", {id=serial, action=action})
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
binding("SPACE","pause")
binding("RIGHT","forward")
binding("LEFT","back")
binding("UP","louder")
binding("DOWN","quieter")
binding("m","mute")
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
        if desc:find("ArtCNN",1,true) then
            active.art = (desc:find("C4F16",1,true) and "light") or
                         (desc:find("C4F32 DS",1,true) and "classic") or "art"
        end
        if desc:find("feature map 1",1,true) or desc:find("sub%-pixel convolution") then active.film = true end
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


