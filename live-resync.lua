-- Explicitly loaded by the launcher, also usable as ordinary mpv key bindings.
local mp = require "mp"
local options = mp.get_property_native("options/script-opts") or {}

-- Recovery is enabled only for a launcher's per-session state file. Only the
-- first playlist entry and its own replacements belong to this subscription.
local function install_recovery(resolve_source)
    local enabled = type(options.live_title_state_file) == "string" and options.live_title_state_file ~= ""
    local origin, next_path, generation = nil, nil, 0
    local busy, stopped, failed = false, false, false
    local delays = {2, 4, 8, 15, 30, 60}
    local attempts, due, previous_pos, stable = 0, nil, nil, 0
    -- Adapted from Jubo Live Rust 1.1.18 (GPL-3.0, see THIRD_PARTY_NOTICES.md).
    local armed, missing_since, last_tick, next_probe = false, nil, nil, 0
    local function report(state)
        if enabled then mp.commandv("script-message", "livehub-retry-state", state) end
    end
    local first_load_at, played = nil, false
    local startup_limit = 50
    local original_idle = mp.get_property("idle")
    local owns_idle = enabled
    if enabled then
        first_load_at = mp.get_time()
        mp.set_property("idle", "yes")
    end

    local function restore_idle()
        if owns_idle then
            owns_idle = false
            mp.set_property("idle", original_idle or "no")
        end
    end

    local function cancel()
        generation = generation + 1
        busy, stopped, failed = false, true, false
        due, next_path = nil, nil
        report("detached")
        restore_idle()
    end

    local function hint(path)
        if type(path) ~= "string" or path == "" then return "" end
        local file = io.open(path, "rb")
        if not file then return "" end
        local value = file:read(512) or ""
        file:close()
        return value:gsub("^\239\187\191", ""):match("^%s*([A-Z_-]+)") or ""
    end

    local function blocked()
        local room = hint(options.live_title_state_file)
        local relay = hint(options.live_title_relay_file)
        return room == "OFFLINE" or relay == "OFFLINE" or relay == "REPLAY-UNAVAILABLE"
            or relay == "VERIFICATION"
    end

    local function reload(manual, lost_clock)
        local current = mp.get_property("path")
        local path = current or (enabled and not stopped and origin)
        if not path or path == "" or busy then return end
        if not manual and (stopped or blocked() or mp.get_property_native("pause")) then return end
        if manual then
            attempts, due = 0, nil
            mp.osd_message("正在刷新直播流…", 2)
        else
            attempts = math.min(attempts + 1, #delays)
            mp.osd_message(attempts == #delays and "连接仍未恢复，每 60 秒重试一次" or "连接已中断，正在重连…", 2)
        end
        local serial = generation
        busy, due, stable, missing_since = true, nil, 0, nil
        report("busy")
        local function valid()
            local active = mp.get_property("path")
            return generation == serial and (active == current or (not active and failed))
        end
        resolve_source(path, function(new_path)
            if not valid() then return end
            if not manual and (mp.get_property_native("pause") or blocked()
                    or (lost_clock and (mp.get_property_native("seeking")
                        or mp.get_property_number("time-pos") ~= nil))) then
                busy = false
                report("clear")
                return
            end
            next_path, failed = new_path, false
            if mp.commandv("loadfile", new_path, "replace") == nil and busy then
                next_path, busy, failed = nil, false, true
                report("busy")
            end
        end, function()
            if not valid() then return end
            busy = false
            failed = failed or not manual or mp.get_property_native("eof-reached")
            report(failed and "busy" or "clear")
            if manual then mp.osd_message("刷新直播地址失败，可稍后再试", 4) end
        end)
    end

    mp.register_event("start-file", function()
        armed, missing_since, previous_pos, last_tick = false, nil, nil, nil
        local path = mp.get_property("path")
        if next_path and path == next_path then
            origin = path
            next_path = nil
        elseif not origin and not stopped then
            origin = path
        else
            cancel()
        end
    end)

    mp.register_event("file-loaded", function()
        if not stopped then origin = origin or mp.get_property("path") end
        busy, failed = false, false
        if not stopped then report("clear") end
        previous_pos, stable = nil, 0
    end)

    mp.register_event("playback-restart", function()
        for _, track in ipairs(mp.get_property_native("track-list") or {}) do
            if track.selected and (track.type == "audio" or track.type == "video") then
                played = true
                break
            end
        end
    end)

    mp.register_event("end-file", function(event)
        if event.reason == "quit" then
            cancel()
        elseif event.reason == "stop" and not next_path then
            cancel()
        elseif event.reason == "error" or event.reason == "eof" then
            failed, busy = true, false
            report("busy")
        end
    end)
    mp.register_event("shutdown", cancel)
    mp.add_key_binding("Ctrl+r", "reload", function() reload(true) end)
    mp.add_key_binding("Ctrl+j", "reload_legacy", function() reload(true) end)
    if not enabled then return end

    mp.add_periodic_timer(1, function()
        if stopped then return end
        if hint(options.live_title_relay_file) == "OFFLINE-ENDED" then
            cancel()
            mp.commandv("quit")
            return
        end
        if first_load_at and not played and not mp.get_property_native("pause") and (mp.get_time() - first_load_at >= startup_limit or
            (failed and attempts >= 4)) then
            cancel()
            mp.commandv("quit", "2")
            return
        end
        local now = mp.get_time()
        if not last_tick or now - last_tick > 3 then missing_since = nil end
        last_tick = now
        if busy or not origin or mp.get_property_native("pause") or mp.get_property_native("seeking") then
            missing_since, previous_pos = nil, nil
            return
        end
        local terminal = failed or mp.get_property_native("eof-reached")
        if not terminal then
            due = nil
            local pos = mp.get_property_number("time-pos")
            -- A fixed numeric clock is not a missing one. A buffering player
            -- can still advance on its own; never reload on a single read.
            local active = mp.get_property("path")
            if not pos and armed and now >= next_probe and (not active or active == origin) and not blocked() then
                missing_since = missing_since or now
                if now - missing_since >= 20 then
                    missing_since, next_probe = nil, now + 60
                    reload(false, true)
                    return
                end
            else
                missing_since = nil
            end
            if pos and previous_pos and pos > previous_pos and pos - previous_pos < 3 then
                armed = true
                stable = stable + (pos - previous_pos)
                if stable >= 15 then attempts = 0 end
            else
                stable = 0
            end
            previous_pos = pos
            return
        end
        previous_pos, stable, missing_since = nil, 0, nil
        if blocked() then due = nil; return end
        due = due or (now + delays[math.min(attempts + 1, #delays)])
        if now >= due then reload(false) end
    end)
end

install_recovery(function(path, load) load(path) end)

local function live_seek_end()
    if not mp.get_property_native("seekable") then return nil end
    local state = mp.get_property_native("demuxer-cache-state") or {}
    local edge = nil
    for _, range in ipairs(state["seekable-ranges"] or {}) do
        if type(range["end"]) == "number" and type(range.start) == "number"
            and range["end"] - range.start >= 1 then
            edge = math.max(edge or 0, range["end"] - 1)
        end
    end
    return edge
end

mp.add_key_binding("Ctrl+l", "jump_live", function()
    local cache_end = live_seek_end()
    if cache_end then
        mp.commandv("seek", cache_end, "absolute", "exact")
        mp.osd_message("正在追到缓存末尾…", 2)
    else
        mp.commandv("script-binding", "live_resync/reload")
    end
end)

local auto_timer
mp.add_key_binding(nil, "auto_toggle", function()
    if auto_timer then
        auto_timer:kill()
        auto_timer = nil
        mp.osd_message("自动追直播已关闭", 2)
    else
        auto_timer = mp.add_periodic_timer(5, function()
            local pos = mp.get_property_number("time-pos")
            local edge = live_seek_end()
            if not mp.get_property_native("pause") and pos and edge and edge - pos > 6 then
                mp.commandv("seek", edge, "absolute", "exact")
            end
        end)
        mp.osd_message("自动追直播已开启", 2)
    end
end)
