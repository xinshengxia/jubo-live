local real = require "mp"
local options = real.get_property_native("options/script-opts")
local room_file = options.recovery_directory .. "/synthetic-room-state.txt"
local relay_file = options.recovery_directory .. "/synthetic-relay-state.txt"
local function write(path, text)
    local f = assert(io.open(path, "wb")); f:write(text); f:close()
end

local function fixture(in_session, fail_first)
    write(room_file, "LIVE"); write(relay_file, "")
    local target = "https://example.invalid/synthetic"
    local props = {["playlist-current-pos"]=0, ["playlist/0/id"]=7, ["playlist/0/filename"]=target,
        path=target, idle="no", pause=false, ["time-pos"]=0,
        ["track-list"]={{type="video",selected=true}}}
    local callbacks, bindings, ticks, loads = {}, {}, {}, {}
    local state = {now=0, remaining_errors=0, props=props, loads=loads}
    local fake = {
        get_property_native=function(key)
            if key == "options/script-opts" then
                return in_session and {live_title_state_file=room_file, live_title_relay_file=relay_file} or {}
            end
            return props[key]
        end,
        get_property=function(k) return props[k] end,
        get_property_number=function(k) return props[k] end,
        set_property=function(k,v) props[k]=v end,
        get_time=function() return state.now end,
        osd_message=function(text) state.message=text end,
        register_event=function(k,fn) callbacks[k]=fn end,
        add_key_binding=function(_,key,fn) bindings[key]=fn end,
        remove_key_binding=function(key) bindings[key]=nil end,
        add_periodic_timer=function(_,fn) ticks[#ticks+1]=fn;return {kill=function() end} end,
        commandv=function(command,path,value)
            if command == "script-message" and value=="detached" then state.detached=true end
            if command == "quit" then state.quit_requested = (state.quit_requested or 0) + 1; return end
            if command ~= "loadfile" then return end
            loads[#loads+1]=state.now
            callbacks["end-file"]({reason="stop"})
            props.path=path
            props["playlist-current-pos"],props["playlist/0/filename"]=0,path
            props["playlist/0/id"]=(props["playlist/0/id"] or 0)+1
            callbacks["start-file"]({playlist_entry_id=props["playlist/0/id"]})
            if state.remaining_errors>0 then
                state.remaining_errors=state.remaining_errors-1
                props.path=nil; callbacks["end-file"]({reason="error"})
            else
                props["eof-reached"]=false;props["time-pos"]=0;callbacks["file-loaded"]();callbacks["playback-restart"]()
            end
            return true
        end
    }
    package.loaded.mp=fake
    dofile(options.recovery_source)
    callbacks["start-file"]({playlist_entry_id=7})
    if fail_first=="pending" then props["time-pos"]=nil
    elseif fail_first then props.path=nil;callbacks["end-file"]({reason="error"})
    else callbacks["file-loaded"]();callbacks["playback-restart"]() end
    function state:ready() props["time-pos"]=0;callbacks["file-loaded"]();callbacks["playback-restart"]() end
    function state:fail() props.path=nil;callbacks["end-file"]({reason="error"}) end
    function state:tick(seconds)
        for _=1,seconds do
            self.now=self.now+1
            if not self.freeze and props["time-pos"] and props.path and not props.pause and not props["eof-reached"] then
                props["time-pos"]=props["time-pos"]+1
            end
            for _,fn in ipairs(ticks) do fn() end
        end
    end
    function state:eof() props["eof-reached"]=true end
    function state:stop() callbacks["end-file"]({reason="stop"}); props.path=nil end
    function state:change() callbacks["end-file"]({reason="stop"}); props.path="next-local-file"; callbacks["start-file"](); callbacks["file-loaded"]() end
    function state:quit() callbacks.shutdown() end
    state.manual, state.legacy, state.bindings = bindings.reload, bindings.reload_legacy, bindings
    return state
end

local ok,err=pcall(function()
    local s=fixture(true, true)
    assert(s.props.idle=="yes", "idle owned before the first successfully loaded file")
    s:tick(4);assert(#s.loads==1 and s.props.path, "recover from failure before first file-loaded")
    s=fixture(true,true);s.remaining_errors=20;s:tick(55)
    assert(#s.loads==4 and s.quit_requested==1 and s.props.idle=="no","startup failure has bounded retries")
    assert(not s.detached,"startup failure is not a playlist change")
    s=fixture(true,true);s.props.pause=true;s:tick(80)
    assert(#s.loads==0 and not s.quit_requested,"pause suspends startup retries")
    s.props.pause=false;s:tick(4)
    assert(#s.loads==1 and s.props.path and not s.quit_requested,"manual pause must not consume the startup timeout")
    s=fixture(true,true);write(relay_file,"VERIFICATION");s:tick(30)
    s.props.pause=true;s:tick(80);s.props.pause=false;s:tick(19)
    assert(not s.quit_requested,"startup must retain the remaining active time")
    s:tick(1);assert(s.quit_requested==1,"pause must not reset the startup budget")
    for _,hint in ipairs({"REPLAY-UNAVAILABLE|synthetic","OFFLINE","VERIFICATION"}) do
        s=fixture(true,"pending");s:tick(30);write(relay_file,hint);s:tick(590)
        assert(not s.quit_requested and #s.loads==0,"do not close an open relay while waiting for "..hint)
        write(relay_file,"ONLINE");s:tick(19)
        assert(not s.quit_requested,"waiting must not spend the remaining startup budget")
        s:ready();s:tick(80)
        assert(not s.quit_requested and #s.loads==0,"media should start on the original connection")
        s=fixture(true,"pending");s:tick(30);write(relay_file,hint);s:tick(120)
        s:fail();s:tick(19);assert(not s.quit_requested,"retain time spent before a relay wait")
        s:tick(1);assert(s.quit_requested==1,"a stale relay hint must not keep a dead connection open")
    end
    s=fixture(true,"pending");write(room_file,"OFFLINE");s:tick(50)
    assert(s.quit_requested==1,"a room hint alone is not a relay wait")
    s=fixture(true,"pending");write(relay_file,"OFFLINE123");s:tick(50)
    assert(s.quit_requested==1,"invalid relay hints must not suspend startup")
    s=fixture(true,"pending");write(relay_file,"VERIFICATION123");s:tick(50)
    assert(s.quit_requested==1,"an invalid verification hint must not suspend startup")
    s=fixture(true,"pending");write(relay_file,"VERIFICATION");s:tick(120)
    s.props["playlist/0/id"]=9; write(relay_file,"OFFLINE-ENDED");s:tick(1)
    assert(s.detached and not s.quit_requested,"ending the old room cannot close the pending replacement")
    s=fixture(true,"pending");s:tick(49);s.props.path="replacement";s:tick(1)
    assert(s.detached and not s.quit_requested,"a startup deadline cannot close a replacement")
    s=fixture(true,"pending");write(relay_file,"OFFLINE");s:tick(80)
    s.props.pause=true;write(relay_file,"OFFLINE-ENDED");s:tick(1)
    assert(s.quit_requested==1 and not s.detached,"terminal offline wins over waiting and pause")
    s=fixture(true);write(relay_file,"OFFLINE-ENDED");s:tick(100)
    assert(#s.loads==0 and s.quit_requested==1 and s.props.idle=="no","confirmed terminal ends the owned playback")
    s=fixture(false);s:eof();s:tick(100);assert(#s.loads==0 and s.props.idle=="no","normal mpv file must not auto-reload")
    s:manual();assert(#s.loads==1,"ordinary explicit binding remains available")
    -- During a switch, path can still name the stream being unloaded.
    s=fixture(true);s.props["playlist/0/id"]=8;s.props["playlist/0/filename"]="movie"
    s:manual();assert(s.detached and #s.loads==0,"the selected replacement wins over stale path")
    s=fixture(true);s.props["playlist-current-pos"]=1
    s.props["playlist/1/id"]=8;s.props["playlist/1/filename"]=s.props.path
    s:manual();assert(s.detached and #s.loads==0,"different entries may share the same URL")
    s=fixture(true);s.props["playlist/0/id"]=nil;s.props["playlist/0/filename"]="movie"
    s:legacy();assert(s.detached and #s.loads==0,"protect a new filename without playlist IDs")
    s=fixture(true,"pending");s.props["playlist/1/id"]=8;s.props["playlist/1/filename"]="later"
    s:manual();s:manual()
    assert(not s.detached and #s.loads==2,"follow the current entry and each successful reload")
    s=fixture(true,true);s.props["playlist-current-pos"]=-1;s:tick(4)
    assert(not s.detached and #s.loads==1,"a temporary empty playlist must not disable recovery")
    s=fixture(true);s.props.path="pending-file";s:manual()
    assert(#s.loads==0,"ignore a queued refresh before the new start-file")
    s:change();s:manual();s:legacy()
    assert(s.detached,"a real playlist change must release ownership")
    assert(not s.bindings.reload and not s.bindings.reload_legacy,"release both session shortcuts")
    assert(#s.loads==0 and s.props.path=="next-local-file","detached refresh must leave the new playlist alone")
    s=fixture(true);s:eof();s.props.pause=true;s:tick(60);assert(#s.loads==0,"respect explicit pause")
    s:manual();assert(#s.loads==1 and s.props.pause,"manual refresh preserves deliberate pause")
    s.props.pause=false;s:eof();s:tick(4);assert(#s.loads==2 and not s.props.pause,"resume after clean EOF")
    s=fixture(true);s:eof();write(room_file,"OFFLINE");s:tick(90);assert(#s.loads==0,"confirmed offline waits")
    write(room_file,"LIVE");s:tick(4);assert(#s.loads==1,"positive live status resumes")
    s:eof();write(relay_file,"REPLAY-UNAVAILABLE|synthetic");s:tick(80);assert(#s.loads==1,"unavailable replay waits")
    write(relay_file,"VERIFICATION");s:tick(80);assert(#s.loads==1,"verification waits")
    write(relay_file,"");write(room_file,"LOOP");s:tick(12);assert(#s.loads==2,"playable replay is recoverable")
    s=fixture(true);write(room_file,"UNKNOWN");s.remaining_errors=7;s:eof();s:tick(320)
    assert(#s.loads==8 and s.props.path and s.loads[7]-s.loads[6]>=60,"long outage backs off and later recovers")
    s:tick(18);local now=s.now;s:eof();s:tick(4);assert(#s.loads==9 and s.loads[9]-now<=4,"sustained media resets delay")
    s=fixture(true);s.props["time-pos"]=nil;s:tick(30)
    assert(#s.loads==0,"no progress yet")
    s.props["time-pos"]=0;s:tick(3);s.freeze=true;s:tick(30)
    assert(#s.loads==0,"a fixed numeric clock must not trigger a reload")
    s.freeze=false;s.props["time-pos"]=nil;s:tick(20)
    assert(#s.loads==0,"twenty seconds since the first missing observation are required")
    s:tick(1);assert(#s.loads==1,"clock loss after progression")
    s:tick(3);s.props["time-pos"]=nil;s:tick(60)
    assert(#s.loads==1,"cooldown before another clock evaluation")
    s:tick(17);assert(#s.loads==2,"next attempt needs a full new observation period")
    for _,guard in ipairs({"pause","seeking","offline","verification","suspend","switch"}) do
        s=fixture(true);s:tick(4);s.props["time-pos"]=nil;s:tick(16)
        if guard=="offline" then write(room_file,"OFFLINE")
        elseif guard=="verification" then write(relay_file,"VERIFICATION")
        elseif guard=="suspend" then s.now=s.now+12
        elseif guard=="switch" then s:change()
        else s.props[guard]=true end
        s:tick(8);s.props[guard]=false;write(room_file,"LIVE");write(relay_file,"")
        s:tick(10);assert(#s.loads==0,"clock guard: "..guard)
    end
    for _,action in ipairs({"stop","change","quit"}) do
        s=fixture(true);s:eof();s:tick(1);s[action](s);s:eof();s:tick(80)
        assert(#s.loads==0 and s.props.idle=="no","cancel after "..action)
        assert(action~="quit" or not s.detached,"closing mpv is not a playlist change")
    end
end)
package.loaded.mp=real
if not ok then real.msg.error(tostring(err)) end
real.msg.info(ok and "PASS: session EOF, pause, manual reload, offline/replay, long outage and cancellation" or "FAIL: recovery")
real.commandv("quit",ok and 0 or 1)
