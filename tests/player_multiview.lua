-- Lua 5.1+ / LuaJIT. Synthetic sessions only. No real player, clock or file IO.
local script = assert(loadfile("live-resync.lua") or loadfile("assets/lua/live-resync.lua"))
local real_open, real_remove, real_time = io.open, os.remove, os.time
local function session()
    local p = {["options/script-opts"]={live_title_state_file="room"},
        pid=77, path="stream", ["playlist-current-pos"]=0, ["playlist/0/id"]=11,
        ["playlist-count"]=1, ["time-pos"]=8, ["track-list"]={{type="video",selected=true}},
        pause=false, mute=false, deband=true, interpolation=true,
        scale="lanczos", dscale="mitchell", cscale="spline36", idle="no"}
    local t = {files={}, p=p, quits=0, serial=0, now=500}
    local mp, events, watch, ticks = {}, {}, {}, {}
    function mp.get_property_native(key) return p[key] end
    mp.get_property, mp.get_property_number = mp.get_property_native, mp.get_property_native
    function mp.set_property_native(key, value)
        p[key]=value
        if watch[key] then watch[key](key,value) end
        return true
    end
    t.set,mp.set_property=mp.set_property_native,mp.set_property_native
    function mp.register_event(k,fn)
        events[k]=events[k] or {}
        table.insert(events[k],fn)
    end
    function t.emit(k,data)
        for _,fn in ipairs(events[k] or {}) do fn(data or {}) end
    end
    function mp.get_time() return t.now end
    function mp.observe_property(k,_,fn) watch[k]=fn end
    function mp.add_key_binding() end
    function mp.remove_key_binding() end
    function mp.commandv(cmd)
        if cmd=="quit" then t.quits=t.quits+1 else assert(cmd=="script-message") end
    end
    function mp.add_periodic_timer(delay,fn)
        ticks[delay]=fn
        return {kill=function() ticks[delay]=nil end}
    end
    function t.advance()
        for _=1,3 do if ticks[0.14] then ticks[0.14]() end end
    end
    function t.write(index,action,owner,gen,age)
        t.serial=t.serial+1
        t.files["room.multi"..index]=string.format("v1 %d %d %d %s %032x\n",
            t.now-(age or 0),owner or p.pid,gen or 1,action,t.serial)
    end
    os.time=function() return t.now end
    os.remove=function(key) t.files[key]=nil end
    io.open=function(key,mode)
        assert(mode=="rb")
        if t.files[key] then
            return {read=function(_,max) return t.files[key]:sub(1,max) end,close=function() end}
        end
    end
    package.loaded.mp,package.loaded["mp.utils"]=mp,{}
    script()
    t.emit("start-file",{playlist_entry_id=11})
    t.emit("file-loaded")
    t.emit("playback-restart")
    return t
end
-- The old path can outlive an item while loadfile is committing a switch.
-- Unknown identity must not authorize a destructive or audible group command.
for _,case in ipairs({"unknown","negative","missing","different","partial"}) do
    local item=session()
    item.p.volume=37
    if case=="unknown" then item.p["playlist-current-pos"]=nil
    elseif case=="negative" then item.p["playlist-current-pos"]=-1; item.p["playlist-pos"]=0
    elseif case=="missing" then item.p["playlist/0/id"]=nil
    elseif case=="different" then item.p["playlist/0/id"]=14; item.p["playlist/0/filename"]="stream"
    elseif case=="partial" then item.p["playlist/0/id"]=nil;item.p["playlist/0/filename"]="stream" end
    item.write(1,"economy");item.write(2,"pause");item.write(3,"close");item.advance()
    assert(item.quits==0 and not item.p.mute and not item.p.pause and item.p.volume==37,
        "uncertain ownership: "..case)
end
local t=session()
t.write(1,"economy"); t.write(2,"pause"); t.advance()
assert(t.p.mute and t.p.pause and not t.p.deband and not t.p.interpolation)
assert(t.p.scale=="bilinear" and t.p.dscale=="bilinear" and t.p.cscale=="bilinear")
t.write(1,"quiet"); t.advance()
assert(t.p.mute and t.p.pause and t.p.deband and t.p.interpolation)
assert(t.p.scale=="lanczos" and t.p.dscale=="mitchell" and t.p.cscale=="spline36")
t.write(1,"normal"); t.write(2,"resume"); t.advance()
assert(not t.p.pause and not t.p.mute)
-- Do not resume a manual pause or unmute an already muted player.
t=session(); t.p.pause=true; t.p.mute=true
t.write(1,"quiet"); t.write(2,"pause"); t.advance()
t.write(1,"normal"); t.write(2,"resume"); t.advance()
assert(t.p.pause and t.p.mute)
-- Do not undo a later manual change or reapply a consumed request.
t=session(); t.write(1,"economy"); t.write(2,"pause"); t.advance()
t.set("pause",false); t.set("mute",false); t.set("scale","spline36")
t.advance()
assert(not t.p.pause and not t.p.mute)
t.set("pause",true); t.set("mute",true)
t.write(1,"normal"); t.write(2,"resume"); t.advance()
assert(t.p.pause and t.p.mute and t.p.scale=="spline36")
t=session()
for _,bad in ipairs({{99,1,0},{77,2,0},{77,1,4},{77,1,-1}}) do
    t.write(3,"close",bad[1],bad[2],bad[3]); t.advance()
end
t.write(1,"close"); t.write(3,"pause"); t.write(2,"quiet"); t.advance()
assert(t.quits==0 and not t.p.pause and not t.p.mute)
t.write(3,"close"); t.files["room.multi3"]=t.files["room.multi3"]:sub(1,-2); t.advance()
assert(t.quits==0)
t.p["playlist-count"]=2; t.write(3,"close"); t.advance()
t.p["playlist-count"]=1; t.advance()
assert(t.quits==0)
t.write(1,"economy"); t.write(2,"pause"); t.advance()
t.p["playlist/0/id"]=12; t.write(3,"close"); t.advance()
assert(t.quits==0)
t.p.path="other"; t.emit("start-file",{playlist_entry_id=12})
assert(not t.p.pause and not t.p.mute and t.p.scale=="lanczos")
t.write(3,"close",77,2); t.advance()
assert(t.quits==0)
t=session(); t.write(3,"close"); t.advance(); t.advance()
assert(t.quits==1)
io.open,os.remove,os.time=real_open,real_remove,real_time
