-- Lua 5.1 / LuaJIT / Lua 5.4. Run from the checkout root. Simulate the timing
-- controller with a synthetic clock. No window, process, FFI or network.
local file = assert(io.open("assets/player-styles/mpv/scripts/stats.lua", "rb"))
local source = file:read("*a")
file:close()
local offset = assert(source:find("local supported, region = pcall(windows_region)", 1, true))
local load_chunk = loadstring or load
local controller = assert(load_chunk([[
    local mp, read, observe, redraw, windows_region, create_feedback_reader = ...
    local prop = "vo-presentation-delay"
]] .. source:sub(offset)))

local now, created, active, latest, drawn = 0, 0, false, nil, ""
local timers, events, observers, keys = {}, {}, {}, {}
local prop = "vo-presentation-delay"
local values = {
    fullscreen=true, ["current-vo"]="gpu-next", ["current-gpu-context"]="d3d11",
    ["d3d11-flip"]=true, ["d3d11-sync-interval"]=1,
}
local function get(k, default)
    if values[k] == nil then return default end
    return values[k]
end
local function observe(k, _, cb) observers[k] = cb end
local mp = {
    get_property=get, get_property_number=get, get_property_native=get,
    observe_property=observe, unobserve_property=function() end,
    get_time=function() return now end,
    get_opt=function() return nil end,
    register_event=function(k, fn) events[k]=fn end,
    add_key_binding=function(k, _, fn) keys[k]=fn end,
    osd_message=function(text) drawn=text end,
    set_osd_ass=function(_, _, text) drawn=text end,
}
function mp.add_periodic_timer(interval, fn)
    local t = {running=true}
    function t:is_enabled() return self.running end
    function t:kill() self.running=false end
    function t:resume() self.running=true end
    function t:fire() if self.running then fn() end end
    timers[interval]=t
    return t
end
local function redraw()
    local native = mp.get_property_number(prop)
    mp.osd_message("A-V: +1.00 ms" .. (native and " Presentation: native" or ""))
end
function mp.commandv(_, name)
    if name == "stats/display-page-1-toggle" then redraw() end
end
local function windows_region()
    return {restore=function() active=false end, apply=function() active=true;return true end}
end
local function reader()
    created=created+1
    return {
        poll=function() latest=values.feedback;return latest end,
        current=function() return latest end,
        reset=function() latest=nil end,
        failed=function() return values.failed end,
    }
end
controller(mp, get, observe, redraw, windows_region, reader)
local slow, fast = timers[0.12], timers[0.008]
local function tick(n)
    for _=1,n do
        for _=1,15 do now=now+0.008; fast:fire() end
        slow:fire()
    end
end
local function change(k,v) values[k]=v;observers[k]() end
assert(not slow.running and not fast.running and created==0)
redraw();tick(5)
assert(active and created==0, "ordinary stats must not run QPC")
mp.osd_message("page 2");tick(3)
assert(not active and not slow.running and not fast.running)
keys["Ctrl+i"]();values.feedback=0.005;tick(2)
assert(fast.running and created==1 and drawn:find("+5.00 ms",1,true))
mp.set_osd_ass(0,0,"page 2");tick(2)
assert(not fast.running and not slow.running and not latest)
redraw();tick(3)
assert(fast.running and drawn:find("+5.00 ms",1,true))
change("pause",true);tick(3)
assert(not fast.running and not latest and not drawn:find("QPC"))
change("pause",false);values.feedback=0.012;tick(2)
assert(drawn:find("+12.00 ms",1,true), "temporary page must repaint after resume")
values[prop]=0;tick(2)
assert(not fast.running and drawn:find("native"), "a native zero is a valid sample")
values[prop]=nil
local cb = function() end
mp.observe_property(prop,"number",cb)
values.feedback=0.003;redraw();tick(4);redraw()
assert(drawn:find("+3.00 ±0.00 ms",1,true), "persistent samples must be separate from native history")
mp.unobserve_property(cb)
keys["Ctrl+i"]();tick(5)
assert(not fast.running and not latest and active)
events["end-file"]();tick(10)
assert(not active and not slow.running and not fast.running and not latest)
keys["Ctrl+i"]();values.failed=true;tick(3)
assert(not fast.running, "a rejected build must stop the reader")
events.shutdown()
assert(not slow.running and not fast.running)
print("PASS stats timing: native, zero, QPC, pause, pages, re-entry, failed verification and shutdown")
