local real = require "mp"
local utils = require "mp.utils"
local options = real.get_property_native("options/script-opts")
local original_mp, original_getenv = mp, os.getenv
local source = "https://live.bilibili.com/1"
local properties = {path=source}
local hooks, events = {}, {}
local resolution, backup_calls = "native", 0
local candidates = {
    {Url="https://first.invalid/synthetic", Quality=400},
    {Url="https://second.invalid/synthetic", Quality=400},
    {Url="https://third.invalid/synthetic", Quality=250}
}
local fake = {
    add_hook=function(name, _, callback) hooks[name]=callback end,
    register_event=function(name, callback) events[name]=callback end,
    get_property=function(key) return properties[key] end,
    set_property=function(key, value) properties[key]=value end,
    commandv=function(_, message, quality) assert(message=="livehub-playback-quality"); properties.quality=quality end,
    command_native_async=function(command, callback)
        local mode=command.args[2]
        local rows
        if mode=="--bili-native-candidates" then rows=resolution=="native" and candidates or {}
        else
            assert(mode=="--bili-backup-candidate")
            backup_calls=backup_calls+1
            rows={{Url="https://backup.invalid/synthetic"}}
        end
        callback(true,{status=0,stdout=utils.format_json(rows)})
    end
}
local function hook(name)
    local deferred, continued = false, false
    hooks[name]({defer=function() deferred=true end, cont=function() continued=true end})
    assert(deferred == continued, "deferred hook must always continue")
end
local ok, err = pcall(function()
    mp = fake
    os.getenv = function(key)
        local vars={JUBO_BILI_ROOM="1",JUBO_BILI_RESOLVER="fixture.exe",JUBO_BILI_YTDLP="fixture-yt.exe"}
        return vars[key]
    end
    dofile(options.candidates_source)
    hook("on_load")
    assert(properties["stream-open-filename"]==candidates[1].Url and properties.quality=="400", "first candidate")
    hook("on_load_fail")
    assert(properties["stream-open-filename"]==candidates[2].Url and backup_calls==0, "failed first CDN uses the next candidate")
    events["end-file"]({reason="error"})
    hook("on_load")
    assert(properties["stream-open-filename"]==candidates[3].Url and properties.quality=="250", "next load resumes at third CDN and reports quality")
    hook("on_load_fail")
    assert(properties["stream-open-filename"]=="https://backup.invalid/synthetic" and backup_calls==1, "use backup after the last candidate")
    events["end-file"]({reason="eof"})
    hook("on_load")
    assert(properties["stream-open-filename"]==candidates[1].Url, "rotation restarts after using backup")
    resolution="failed"
    hook("on_load")
    assert(properties["stream-open-filename"]=="https://backup.invalid/synthetic" and backup_calls==2, "resolver failure uses backup")
end)
mp, os.getenv=original_mp, original_getenv
if not ok then real.msg.error(tostring(err)) end
real.msg.info(ok and "PASS: ordered CDN failover, requested fallback and actual quality" or "FAIL: Bili candidate failover")
real.commandv("quit",ok and 0 or 1)
