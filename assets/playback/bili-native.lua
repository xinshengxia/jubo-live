-- Use the original room on each load so that refreshed signatures are never
-- persisted. Keep a cursor when a CDN fails, even across a loadfile retry.
local utils = require "mp.utils"
local room = os.getenv("JUBO_BILI_ROOM")
local resolver = os.getenv("JUBO_BILI_RESOLVER")
if not room or not room:match("^%d+$") or not resolver then return end
local source = "https://live.bilibili.com/" .. room
local candidates, position, attempted_key, use_backup = {}, 1, nil, false

local function resolve(mode, callback)
    -- A rejected command may still have a queued completion. Resume each
    -- deferred on_load hook exactly once, including on a launch error.
    local finished = false
    local function finish(rows)
        if finished then return end
        finished = true
        callback(type(rows) == "table" and rows or {})
    end
    local dispatched, id, err = pcall(mp.command_native_async, {
        name = "subprocess", playback_only = true, capture_stdout = true,
        args = {resolver, mode, room, os.getenv("JUBO_BILI_QUALITY") or "best",
                os.getenv("JUBO_BILI_COOKIE_FILE") or ""}
    }, function(ok, result)
        local rows = ok and result and result.status == 0 and utils.parse_json(result.stdout or "")
        finish(rows)
    end)
    if not dispatched or (id == nil and err) then finish({}) end
end

local function apply(candidate)
    if type(candidate) ~= "table" or type(candidate.Url) ~= "string" or
        not candidate.Url:match("^https?://%S+$") then return false end
    attempted_key = candidate.Url
    mp.set_property("stream-open-filename", candidate.Url)
    mp.set_property("file-local-options/ytdl", "no")
    mp.set_property("file-local-options/referrer", "https://live.bilibili.com/")
    mp.commandv("script-message", "livehub-playback-quality", tostring(candidate.Quality or 0))
    return true
end

local function apply_route()
    while position <= #candidates do
        if apply(candidates[position]) then return true end
        position = position + 1
    end
    return false
end

local function backup(hook)
    use_backup = true
    if not os.getenv("JUBO_BILI_YTDLP") then hook:cont(); return end
    resolve("--bili-backup-candidate", function(rows)
        apply(rows[1])
        hook:cont()
    end)
end

mp.add_hook("on_load", 1, function(hook)
    if mp.get_property("path") ~= source then return end
    hook:defer()
    attempted_key, use_backup = nil, false
    resolve("--bili-native-candidates", function(rows)
        candidates = rows
        -- The refreshed CDN list can have fewer entries than the last one.
        if position > #rows then position = 1 end
        if not apply_route() then backup(hook); return end
        hook:cont()
    end)
end)

-- mpv retries the demuxer once after on_load_fail. The next automatic
-- loadfile starts at the next route if both attempts in this load fail.
mp.add_hook("on_load_fail", 1, function(hook)
    if mp.get_property("path") ~= source or use_backup or not attempted_key then return end
    position = position + 1
    if apply_route() then return end
    hook:defer()
    backup(hook)
end)

mp.register_event("end-file", function(event)
    if event.reason ~= "error" and event.reason ~= "eof" then return end
    if use_backup or position >= #candidates then position = 1
    elseif attempted_key then position = position + 1 end
end)
