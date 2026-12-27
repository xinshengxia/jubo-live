-- Adapted from Jubo Live Rust 1.1.20 (GPL-3.0, see THIRD_PARTY_NOTICES.md).
-- Lua 5.1+ / LuaJIT fixture. No windows, file writes, players or network.
local script = assert(loadfile("live-resync.lua"))
local real_time, real_open, real_remove = os.time, io.open, os.remove

local function trial(mode)
    local now, t, pid = 100, 0, 17
    local events, props, watchers, binds, files, ticks = {}, {}, {}, {}, {}, {}
    local mp = {}
    local env = { p=props, files=files, keys=binds, ticks=ticks, seeks={}, notices={}, rates={} }
    props["options/script-opts"] = {live_title_state_file="session", live_resync_edge=mode}
    props.path, props.pid, props.speed, props["time-pos"] = "synthetic", pid, 1, 10
    props["demuxer-start-time"],props["options/rebase-start-time"] = 3000,true
    props["cache-secs"],props["demuxer-readahead-secs"] = 3,2
    props["audio-pitch-correction"],props["demuxer-cache-duration"] = true,3
    props["partially-seekable"] = true
    props["demuxer-cache-state"] = {["seekable-ranges"]={{start=0,["end"]=14}}}
    function mp.get_property_native(k) return props[k] end
    mp.get_property_number,mp.get_property=mp.get_property_native,mp.get_property_native
    function mp.get_time() return now end
    function mp.register_event(name,cb)
        events[name]=events[name] or {}
        table.insert(events[name],cb)
    end
    function mp.add_key_binding(_,name,cb) binds[name]=cb end
    function mp.remove_key_binding(name) binds[name]=nil end
    function mp.add_periodic_timer(duration,cb)
        ticks[duration]=cb
        return {kill=function() ticks[duration]=nil end}
    end
    function mp.observe_property(k,_,cb) watchers[k]=cb end
    function mp.osd_message(txt) table.insert(env.notices,txt) end
    function mp.commandv(name,where,how,accuracy)
        if name=="seek" then
            assert(how=="absolute" and accuracy=="exact")
            if env.reject_seek then return nil end
            table.insert(env.seeks,where)
            env.emit("seek")
        else assert(name=="script-message",name) end
        return true
    end
    function env.set(k,v)
        props[k]=v
        if watchers[k] then watchers[k](k,v) end
        return true
    end
    function mp.set_property_number(k,v)
        if k=="speed" then table.insert(env.rates,v) end
        return env.set(k,v)
    end
    mp.set_property=mp.set_property_number
    function env.emit(name,reason)
        for _,cb in ipairs(events[name] or {}) do cb({reason=reason}) end
    end
    function env.jump(owner,gen,age)
        files["session.jump"]=string.format("v1 %d %d %d\n",os.time()-(age or 0),owner or pid,gen or 1)
    end
    function env.advance(seconds,lag,source)
        local interval = mode=="follow" and .25 or .5
        for _=1,seconds/interval do
            now, t=now+interval, t+interval
            if not props.pause and props["time-pos"] then
                props["time-pos"]=props["time-pos"]+props.speed*interval
            end
            if lag and t%2==interval then
                local pts=props["time-pos"]+(props["options/rebase-start-time"] and 3000 or 0)+lag
                files["session.edge"]=string.format("v1 %d %s %d\n",now*1000,source or "1 1 0", math.floor(pts*1000+.5))
            end
            if ticks[interval] then ticks[interval]() end
        end
    end
    os.time=function() return math.floor(now) end
    os.remove=function(k) files[k]=nil;return true end
    io.open=function(k,access)
        if access=="rb" then
            if not files[k] then return nil end
            return {read=function() return files[k] end,close=function() end}
        end
        assert(access=="wb" and k=="session.lag")
        return {write=function(_,line) files[k]=line end,close=function() end}
    end
    package.loaded.mp,package.loaded["mp.utils"]=mp,{}
    script()
    env.emit("start-file")
    env.emit("file-loaded")
    env.emit("playback-restart")
    return env
end

local e=trial("manual")
e.advance(15,7)
assert(#e.rates==0 and #e.seeks==0 and #e.notices==0 and e.files["session.lag"])
e=trial("follow")
e.advance(4,7)
assert(e.p.speed==1)
e.advance(4,7)
assert(e.p.speed==1.05 and #e.notices==0 and #e.seeks==0)
e.advance(32,7)
assert(e.p.speed==1 and #e.rates==2)
e.advance(50,7)
assert(e.p.speed==1)
e.advance(14,3.8)
assert(e.p.speed==1.03)
e.advance(3,1.8)
assert(e.p.speed==1)
e=trial("follow")
e.advance(8,4)
assert(e.p.speed==1.03)
e.advance(4,5)
assert(e.p.speed==1.05,"accelerate when the gap rises and cache is healthy")
e.advance(4,4.2)
assert(e.p.speed==1.05,"ignore small fluctuations")
e.p["demuxer-cache-duration"]=1.65
e.advance(.25,4.2)
assert(e.p.speed==1.03,"protect a shrinking cache")
e.p["demuxer-cache-duration"]=3
e.advance(4,5)
assert(e.p.speed==1.05)
e.advance(18,5)
assert(e.p.speed==1,"rate changes do not extend the catch-up interval")
e=trial("follow")
e.p["demuxer-cache-duration"]=2
e.advance(8,7)
assert(e.p.speed==1.03,"large gap but small reserve")
e.advance(2,7)
e.p["demuxer-cache-duration"]=3
e.advance(2,7)
assert(e.p.speed==1.05)
e.set("speed",1.2)
e.advance(50,7)
assert(e.p.speed==1.2,"manual override always wins after a rate change")
for _,k in ipairs({"pause","seeking","paused-for-cache"}) do
    e=trial("follow")
    e.advance(8,5)
    assert(e.p.speed==1.05)
    e.set(k,true)
    e.advance(1,6)
    assert(e.p.speed==1 and #e.seeks==0)
    if k=="paused-for-cache" then
        assert(e.p["cache-secs"]==5)
        e.set(k,false);e.advance(2,6);e.set(k,true)
        assert(e.p["cache-secs"]==8)
        e.set(k,false);e.advance(61,1)
        assert(e.p["cache-secs"]==3)
    end
end
e=trial("follow");e.advance(8,5);e.set("speed",1.25);e.advance(80,8)
assert(e.p.speed==1.25 and #e.rates==1)
e.emit("shutdown");assert(e.p.speed==1.25)
e=trial("follow");e.advance(8,5);e.set("pause",true);e.set("pause",false);e.advance(100,5)
assert(e.p.speed==1 and #e.rates==2)
e=trial("follow");e.advance(8,5);e.emit("seek");e.advance(80,6)
assert(e.p.speed==1 and #e.seeks==0)
e=trial("follow");e.advance(8,5);e.advance(4,nil);assert(e.p.speed==1)
e=trial("follow");e.advance(8,5);e.advance(2,7,"1 2 1");assert(e.p.speed==1)
e=trial("follow");e.advance(8,5);e.p["demuxer-cache-duration"]=1.1;e.advance(.25,5);assert(e.p.speed==1)
for _,mode in ipairs({"follow","manual"}) do
    e=trial(mode);e.advance(8,5)
    local jump,toggle=e.keys.jump_live,e.keys.auto_toggle
    e.p.path="other";e.emit("start-file");e.emit("file-loaded");e.emit("playback-restart")
    e.jump(17,2);e.advance(90,5);jump();toggle()
    assert(not e.keys.jump_live and not e.keys.auto_toggle,"release live-only bindings")
    assert(not next(e.ticks) and e.files["session.jump"],"stop consuming old session requests")
    assert(e.p.speed==1 and #e.seeks==0 and #e.notices==0,"queued keys must not affect a replacement file")
end
e=trial("follow");e.p["audio-pitch-correction"]=false;e.advance(10,5);assert(#e.rates==0)
e=trial("follow");e.p["options/rebase-start-time"]=false;e.advance(9,4);assert(e.p.speed==1.03)
e=trial("manual");e.jump(18);e.advance(.5);e.jump(17,2);e.advance(.5);e.jump(17,1,9);e.advance(.5)
assert(#e.seeks==0)
e.jump();e.advance(.5);assert(#e.seeks==1 and e.seeks[1]==13)
e.p["demuxer-cache-state"]={["seekable-ranges"]={{start=0,["end"]=12.5},{start=19,["end"]=30}}}
e.keys.jump_live();assert(#e.seeks==1)
e.set("pause",true);e.keys.jump_live();assert(e.p.pause and #e.seeks==1)
for _,mode in ipairs({"manual","follow"}) do
    e=trial(mode)
    e.keys.jump_live();e.keys.jump_live();e.jump();e.advance(.5)
    assert(#e.seeks==1,"coalesce keyboard and launcher jumps during the same seek")
    e.advance(.5);e.keys.jump_live()
    assert(#e.seeks==2,"a later deliberate jump is still allowed")
    e=trial(mode);e.reject_seek=true;e.keys.jump_live()
    e.reject_seek=false;e.keys.jump_live()
    assert(#e.seeks==1,"a rejected seek allows immediate retry")
end
e=trial("follow");e.keys.jump_live();e.advance(16,6)
assert(e.p.speed==1.05,"our seek alone does not disable following")
e=trial("follow");e.keys.jump_live();e.emit("seek");e.advance(16,6)
assert(e.p.speed==1,"a separate manual seek immediately after a jump must suspend following")
os.time,io.open,os.remove=real_time,real_open,real_remove
