-- SPDX-License-Identifier: GPL-3.0-or-later
-- Both embedded and detached players use the same native commands and menus.
local mp = require "mp"
local input = require "mp.input"
local function bind(key, name, f, options)
    mp.add_forced_key_binding(key, "daily-" .. name, f, options)
end
local function post(action) mp.commandv("script-message-to","observe","aurora-daily",action) end
local function select_item(prompt, items, current, apply)
    if #items == 0 then mp.osd_message("暂无可选项目"); return end
    mp.commandv("script-message-to","osc","osc-hide")
    input.select({prompt=prompt, items=items, default_item=current, submit=apply})
end
local function track_menu(kind, second)
    local audio = kind == "audio"
    local suffix = audio and "音轨" or (second and "次字幕" or "字幕")
    local selector = audio and "aid" or (second and "secondary-sid" or "sid")
    local current = mp.get_property_number(selector)
    local labels, ids, selected = {"关闭" .. suffix}, {"no"}, 1
    for _,t in ipairs(mp.get_property_native("track-list") or {}) do
        if t.type == kind and (not second or t.id ~= mp.get_property_number("sid")) then
            local title = ""
            if t.title and os.getenv("AURORA_REMOTE") ~= "1" then
                title = t.title:gsub("[%c]"," "):sub(1,100) .. "  "
            end
            labels[#labels+1] = t.id .. "    " .. (t.lang or "") .. "  " .. title .. (t.codec or "")
                .. (t["demux-samplerate"] and "   " .. t["demux-samplerate"]/1000 .. " kHz" or "")
                .. (t.external and "   外挂" or "")
            ids[#ids+1] = t.id
            if current == t.id then selected = #ids end
        end
    end
    if #ids == 1 then mp.osd_message("没有其他可用" .. suffix); return end
    select_item("选择" .. suffix, labels, selected, function(i)
        if not ids[i] then return end
        mp.set_property(selector,tostring(ids[i]))
        if not audio and i > 1 then
            mp.set_property_bool(second and "secondary-sub-visibility" or "sub-visibility",true)
        end
    end)
end
local function set_speed(speed)
    local target=math.max(.25,math.min(3,math.floor(speed*100+.5)/100))
    mp.set_property_number("speed",target)
    mp.osd_message(string.format("播放速度   %.2f×",target),1)
end
local function speed_menu()
    local values = {.25,.5,.75,1,1.1,1.2,1.25,1.5,1.75,2,2.5,3}
    local items,index={},1
    local speed=mp.get_property_number("speed",1)
    for i,v in ipairs(values) do
        items[i]=tostring(v) .. "×"
        if math.abs(speed-v)<math.abs(speed-values[index]) then index=i end
    end
    select_item("播放速度", items, index, function(i) if values[i] then set_speed(values[i]) end end)
end
local function volume_menu()
    local items={}
    for i=0,20 do items[i+1]=tostring(i*5) .. "%" end
    local at=math.floor(mp.get_property_number("volume",50)/5+.5)+1
    select_item("音量",items,math.max(1,math.min(#items,at)),function(i)
        if not items[i] then return end
        mp.set_property_number("volume",(i-1)*5)
        if i>1 then mp.set_property_bool("mute",false) end
    end)
end
local function chapter_menu()
    local items={}
    for i,c in ipairs(mp.get_property_native("chapter-list") or {}) do
        items[i]=mp.format_time(c.time) .. "   " .. (c.title or ("章节 " .. i))
    end
    select_item("跳转章节",items,math.max(1,mp.get_property_number("chapter",0)+1),
        function(i) if items[i] then mp.set_property_number("chapter",i-1) end end)
end
mp.register_script_message("aurora-audio",function() track_menu("audio") end)
mp.register_script_message("aurora-sub",function() track_menu("sub") end)
mp.register_script_message("aurora-secondary",function() track_menu("sub",true) end)
mp.register_script_message("aurora-volume",volume_menu)
mp.register_script_message("aurora-speed",speed_menu)
mp.register_script_message("aurora-chapters",chapter_menu)
bind("s","speed",speed_menu)
bind("Shift+F3","secondary",function() track_menu("sub",true) end)
bind("Shift+F4","secondary-visible",function() mp.commandv("cycle","secondary-sub-visibility") end)

local held,hold_key
local function release()
    if not held then return end
    mp.set_property_number("speed",held)
    held,hold_key=nil,nil
    mp.set_property_native("user-data/aurora-hold",nil)
    mp.osd_message(string.format("恢复   %.2f×",mp.get_property_number("speed",1)),.7)
end
local function hold(key, factor)
    bind(key,"hold-" .. key,function(e)
        if e.event=="down" then
            if held then return end
            held=mp.get_property_number("speed",1)
            hold_key=key
            mp.set_property_number("user-data/aurora-hold",held)
            set_speed(held*factor)
        elseif e.event=="up" and hold_key==key then release() end
    end,{complex=true})
end
hold("Ctrl+RIGHT",2)
hold("Ctrl+LEFT",.5)
mp.register_script_message("aurora-release",release)
mp.observe_property("focused","bool",function(_,v) if v==false then release() end end)
for key,step in pairs({["-"]=-.01,["="]=.01,["Ctrl+WHEEL_UP"]=.25,["Ctrl+WHEEL_DOWN"]=-.25,BS=0}) do
    bind(key,"speed-" .. key,function()
        release()
        set_speed(step==0 and 1 or mp.get_property_number("speed",1)+step)
    end,{repeatable=true})
end
for i,property in ipairs({"contrast","brightness","gamma","saturation","hue"}) do
    for j=0,1 do
        local key=tostring((2*i-1+j)%10)
        bind(key,"color-" .. key,function() mp.commandv("osd-msg","add",property,j==0 and -1 or 1) end,{repeatable=true})
    end
end
for key,op in pairs({
    ["Ctrl+UP"]={"sub-pos",-1}, ["Ctrl+DOWN"]={"sub-pos",1},
    ["Shift+UP"]={"sub-scale",.01}, ["Shift+DOWN"]={"sub-scale",-.01},
    ["Shift+F1"]={"secondary-sub-delay",-.1}, ["Shift+F2"]={"secondary-sub-delay",.1},
    ["Alt+WHEEL_UP"]={"video-zoom",.1}, ["Alt+WHEEL_DOWN"]={"video-zoom",-.1}
}) do
    bind(key,"adjust-" .. key,function() mp.commandv("osd-msg","add",op[1],op[2]) end,{repeatable=true})
end
for key,angle in pairs({["Alt+,"]=-90,["Alt+."]=90}) do
    bind(key,"rotate-"..key,function()
        local v=(mp.get_property_number("video-rotate",0)+angle)%360
        mp.set_property_number("video-rotate",v)
        mp.osd_message("旋转   " .. v .. "°")
    end)
end
bind("Alt+0","reset-view",function()
    for _,k in ipairs({"video-rotate","video-zoom","video-pan-x","video-pan-y"}) do mp.set_property_number(k,0) end
    mp.set_property_bool("keepaspect",true)
    mp.osd_message("已恢复画面位置与比例")
end)
local pan
local function drag(_,p)
    if not pan or not p then return end
    mp.set_property_number("video-pan-x",pan.x+(p.x-pan.start.x)/pan.w)
    mp.set_property_number("video-pan-y",pan.y+(p.y-pan.start.y)/pan.h)
end
bind("Alt+MBTN_LEFT","pan",function(e)
    if e.event=="down" then
        local d=mp.get_property_native("osd-dimensions")
        if not d then return end
        pan={start=mp.get_property_native("mouse-pos"), x=mp.get_property_number("video-pan-x",0),
            y=mp.get_property_number("video-pan-y",0), w=math.max(1,d.w-d.ml-d.mr), h=math.max(1,d.h-d.mt-d.mb)}
        mp.observe_property("mouse-pos","native",drag)
    elseif e.event=="up" then
        mp.unobserve_property(drag);pan=nil
    end
end,{complex=true})
bind("B","deband",function() mp.commandv("osd-msg","cycle","deband") end)
bind("A","pitch",function() mp.commandv("osd-msg","cycle","audio-pitch-correction") end)
bind("F","aspect",function() mp.commandv("osd-msg","cycle","keepaspect") end)
bind("R","antiring",function()
    local value=mp.get_property_number("scale-antiring",0)>0 and 0 or .6
    mp.set_property_number("scale-antiring",value)
    mp.set_property_number("dscale-antiring",value)
    mp.osd_message(value==0 and "抗振铃   关" or "抗振铃   开")
end)
bind("b","flash",function()
    if os.getenv("AURORA_NATIVE")=="1" or mp.get_property_bool("user-data/aurora-full",false) then
        mp.commandv("script-message-to","osc","osc-show")
    else post("actions") end
end)
local skip=false
local function skip_chapter()
    if not skip then return end
    local chapters=mp.get_property_native("chapter-list") or {}
    local i=mp.get_property_number("chapter",-1)+1
    if i<=0 or not chapters[i] then return end
    local name=(chapters[i].title or ""):lower():gsub("^%s+",""):gsub("%s+$","")
    for _,word in ipairs({"op","ed","opening","ending","片头","片尾","オープニング","エンディング"}) do
        if name==word or name:match("^"..word.."[%s%d:_%-]") or name:match("[%s:_%-]"..word.."$") then
            if i<#chapters then mp.set_property_number("chapter",i)
            elseif mp.get_property_number("duration") then mp.commandv("seek",100,"absolute-percent+exact") end
            mp.osd_message("已跳过片头片尾章节",1)
            return
        end
    end
end
mp.observe_property("chapter","number",skip_chapter)
mp.register_script_message("aurora-skip",function(mode)
    skip=mode=="yes" or mode=="keep"
    if mode=="yes" then skip_chapter() end
end)
bind("\\","skip",function() post("skip-chapters") end)
