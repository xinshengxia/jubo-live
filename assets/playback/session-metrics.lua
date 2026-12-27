-- Publish only player counters. Alternating slots keep one complete sample
-- available while the other is being written, including on Windows.
local mp = require "mp"
local state = (mp.get_property_native("options/script-opts") or {}).live_title_state_file
if not state or state == "" then return end
local pid = mp.get_property_number("pid")
if not pid then return end
local loaded, generation = false, 0
local entry_id, owned, restart_seen = "", false, false
local early_generation, early_entry
local retrying, detached = false, false
local route_timer, sample_timer
local pending_phase = false
local phase, sequence, played, quality, confirmed_quality = nil, 0, false, 0, 0
mp.register_script_message("livehub-playback-quality", function(value) quality = tonumber(value) or 0 end)

local function playback_phase(value)
    local actual = value == "playing" and quality or confirmed_quality
    if phase == value and confirmed_quality == actual then return end
    phase, confirmed_quality = value, actual
    pending_phase = true
    if value == "playing" then played = true end
end
-- Retry a failed phase write on the next sample. Until the close succeeds,
-- keep the previous complete slot intact, including after a media switch.
local function flush_phase()
    if not pending_phase then return end
    local next_sequence = sequence + 1
    local f = io.open(state .. ".playback" .. (next_sequence % 2), "wb")
    if not f then return end
    local written = f:write(string.format("v2 %d %d %s %d %d\n", pid, next_sequence, phase, played and 1 or 0, confirmed_quality))
    local closed = f:close()
    if written and closed then sequence, pending_phase = next_sequence, false end
end
local function number(property, scale, format, signed)
    local value = mp.get_property_number(property)
    if not value or value ~= value or math.abs(value) == math.huge or (not signed and value < 0) then return "-" end
    return string.format(format, value * scale)
end
local function sample()
    flush_phase()
    if detached and not pending_phase and sample_timer then sample_timer:kill() end
    local now = os.time()
    local values = {"-", "-", "-", "-"}
    if owned and loaded and not mp.get_property_native("idle-active") then
        values[1] = number("avsync", 1000, "%.3f", true)
        values[2] = number("decoder-frame-drop-count", 1, "%.0f")
        values[3] = number("frame-drop-count", 1, "%.0f")
        values[4] = number("demuxer-cache-duration", 1, "%.3f")
    end
    local f = io.open(state .. ".metrics" .. (now % 2), "wb")
    if f then
        local mode = "running"
        if detached then mode = "detached"
        elseif mp.get_property_native("pause") then mode = "paused"
        elseif mp.get_property_native("seeking") then mode = "seeking"
        elseif retrying or mp.get_property_native("eof-reached") then mode = "retrying"
        elseif mp.get_property_native("idle-active") or not loaded or not owned then mode = "idle"
        elseif mp.get_property_native("paused-for-cache") then mode = "buffering" end
        f:write(string.format("v3 %d %d %s %s %s %s %d\n", now, pid, table.concat(values, " "),
            owned and loaded and phase == "playing" and "playing" or "waiting",
            (detached or not owned) and "-" or number("time-pos", 1000, "%.0f"), mode, generation))
        f:close()
    end
end
local function confirm_media()
    if detached or not loaded or not owned or not restart_seen then return end
    for _, track in ipairs(mp.get_property_native("track-list") or {}) do
        if track.selected and (track.type == "audio" or track.type == "video") then
            playback_phase("playing")
            sample()
            return
        end
    end
end

mp.register_script_message("livehub-retry-state", function(value, serial, entry)
    if detached then return end
    if value == "detached" then
        detached, loaded, owned = true, false, false
        if route_timer then route_timer:kill() end
        playback_phase("detached")
        sample()
        return
    end
    -- The resync script owns the replacement decision. A different file
    -- can already be playing before its detach message reaches this script.
    -- Acknowledge only a matching, internally accepted reload, in either
    -- event order. Do not transmit a URL or a path between scripts.
    local n, id = tonumber(serial), tostring(entry or "")
    if n and n ~= generation then
        if value == "clear" and n == generation + 1 then
            early_generation, early_entry = n, id
        end
        return
    end
    if n and id ~= entry_id then return end
    retrying = value == "busy"
    if value == "clear" and n == generation and generation > 1 then
        owned = true
        confirm_media()
    end
end)
playback_phase("waiting")
flush_phase()
mp.register_event("start-file", function(event)
    if detached then return end
    quality, loaded, generation = 0, false, generation + 1
    entry_id, restart_seen = tostring(event and event.playlist_entry_id or ""), false
    owned = generation == 1 or (early_generation == generation and early_entry == entry_id)
    if owned then retrying = false end
    early_generation, early_entry = nil, nil
    playback_phase("loading")
    sample()
end)
mp.register_event("file-loaded", function()
    if detached then return end
    loaded = true
    sample()
end)
mp.register_event("playback-restart", function()
    if not loaded then return end
    restart_seen = true
    confirm_media()
end)
mp.register_event("end-file", function(event)
    if detached then return end
    loaded, restart_seen = false, false
    if event.reason == "error" or event.reason == "eof" then playback_phase("retrying")
    else playback_phase("ended") end
    sample()
end)
sample_timer = mp.add_periodic_timer(1, sample)
-- The launcher only writes this file when the Windows playback endpoint changes.
local route_sequence = 0
local function follow_default_audio_device()
    if detached or not owned then return end
    local f = io.open(state .. ".audio-route", "rb")
    if not f then return end
    local owner, sequence = (f:read(64) or ""):match("^(%d+) (%d+)\n$")
    f:close()
    sequence = tonumber(sequence)
    if tonumber(owner) ~= pid or not sequence or sequence <= route_sequence then return end
    if not loaded or mp.get_property_native("idle-active") then return end
    route_sequence = sequence
    if mp.get_property("current-ao") ~= "openal" then return end
    local device = mp.get_property("audio-device")
    -- Both names select the default. Changing the option recreates only the AO.
    if device == "auto" then
        mp.set_property("audio-device", "")
    elseif device == "" then
        mp.set_property("audio-device", "auto")
    end
end
route_timer = mp.add_periodic_timer(0.5, follow_default_audio_device)
mp.register_event("shutdown", function()
    os.remove(state .. ".metrics0")
    os.remove(state .. ".metrics1")
end)
