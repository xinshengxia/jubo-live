-- Lua 5.1+ / LuaJIT. Synthetic mpv state, no files or actual audio devices.
local script = assert(loadfile("assets/playback/session-metrics.lua"))
local function trial(played, failure, replacement)
    local props = {pid=41, ["time-pos"]=12.5, ["current-ao"]="openal", ["audio-device"]="auto",
        ["options/script-opts"]={live_title_state_file="fixture"},
        ["track-list"]={{type="video",selected=true}}}
    local events, messages, timers, slots = {}, {}, {}, {}
    local marker, switches, phase = nil, 0, nil
    local fail_next, phase_writes = nil, 0
    local function get(k) return props[k] end
    package.loaded.mp = {
        get_property=get,get_property_native=get,get_property_number=get,
        register_event=function(name,cb) events[name]=cb end,
        register_script_message=function(name,cb) messages[name]=cb end,
        add_periodic_timer=function(interval,cb)
            timers[interval]=cb
            return {kill=function() timers[interval]=nil end}
        end,
        set_property=function(k,v)
            assert(k=="audio-device")
            switches=switches+1
            props[k]=v
        end
    }
    io.open=function(path,mode)
        if mode=="rb" then
            assert(path=="fixture.audio-route")
            if marker then return {read=function() return marker end,close=function() end} end
            return nil
        end
        local is_phase=path:find(".playback",1,true)
        local fail, pending
        if is_phase then
            phase_writes=phase_writes+1
            fail,fail_next=fail_next,nil
            if fail=="open" then return nil,"busy" end
        end
        return {write=function(_,value)
            if fail=="write" then return nil,"write error" end
            pending=value
            return true
        end,close=function()
            if fail=="close" then return nil,"flush error" end
            slots[path]=pending
            if is_phase and pending then phase=pending end
            return true
        end}
    end
    os.time=function() return 100 end
    script()
    events["start-file"]({playlist_entry_id=11})
    if replacement then
        events["end-file"]({reason="stop"})
        local report=messages["livehub-retry-state"]
        if replacement=="early" then report("clear","2","12") end
        events["start-file"]({playlist_entry_id=12})
        events["file-loaded"]()
        events["playback-restart"]()
        local function played_now()
            return slots["fixture.metrics0"]:find(" playing ",1,true)~=nil
        end
        if replacement=="early" then
            assert(played_now(),"accept an internal reload announced before start-file")
            return
        end
        report("clear","1","11")
        report("clear","2","13")
        report("clear")
        timers[1]()
        assert(not played_now(),"a new entry cannot claim the old stream's history")
        marker="41 1\n";timers[0.5]()
        assert(switches==0,"do not reroute a pending replacement")
        if replacement=="late" then
            report("clear","2","12")
            assert(played_now(),"confirmed internal reload can arrive after playback-restart")
        else
            report("detached","2","12")
            report("clear","2","12")
            assert(not played_now(),"late clear must never reclaim detached media")
            assert(phase:find(" detached 0 0",1,true),"do not persist a foreign start")
        end
        return
    end
    events["file-loaded"]()
    if played then
        fail_next=failure
        events["playback-restart"]()
        timers[1]()
        assert(slots["fixture.playback1"]=="v2 41 3 playing 1 0\n",
            "restore a failed playback confirmation on the next tick")
        assert(slots["fixture.playback0"]=="v2 41 2 loading 0 0\n",
            "do not overwrite the last confirmed slot while retrying")
    end
    local follow=assert(timers[0.5])
    marker="42 1\n";follow();assert(switches==0,"do not act on another PID")
    marker="41 1\n";follow();follow();assert(switches==1,"follow a new endpoint only once")
    props["audio-device"]="openal/explicit"
    marker="41 2\n";follow();assert(switches==1,"preserve a selected device")
    props["audio-device"]="auto"
    props["current-ao"]="wasapi"
    marker="41 3\n";follow();assert(switches==1,"do not reconfigure another output")
    props["current-ao"]="openal"
    local settled=phase_writes
    for i=1,3600 do timers[1]() end
    assert(phase_writes==settled,"do not keep writing an unchanged phase")
    fail_next=failure
    messages["livehub-retry-state"]("detached")
    events["start-file"]();events["file-loaded"]();events["playback-restart"]()
    marker="41 4\n";follow()
    assert(switches==1 and not timers[0.5],"stop routing after the user replaces the live stream")
    if failure then assert(timers[1],"keep retrying the final marker")() end
    assert(slots["fixture.metrics0"]:find("waiting - detached ",1,true),
        "replacement media must not count as live playback progress")
    assert(phase:match(" detached "..(played and "1" or "0").." 0\n$"),
        "preserve only the original playback confirmation when switching files")
    assert(phase:match("^v2 41 "..(played and "4" or "3").." detached "),
        "retry a failed detach in the same inactive slot")
    assert(not timers[1],"stop sampling after the detach marker is durable")
end
for _,failure in ipairs({false,"open","write","close"}) do
    trial(false,failure)
    trial(true,failure)
end
for _,order in ipairs({"early","late","unrelated"}) do trial(false,false,order) end
