-- Publish only player counters. Alternating slots keep one complete sample
-- available while the other is being written, including on Windows.
local mp = require "mp"
local state = (mp.get_property_native("options/script-opts") or {}).live_title_state_file
if not state or state == "" then return end
local pid = mp.get_property_number("pid")
if not pid then return end
local loaded, generation = false, 0
local retrying, detached = false, false
mp.register_script_message("livehub-retry-state", function(value)
    retrying = value == "busy"
    detached = detached or value == "detached"
end)
local phase, sequence, played, quality, confirmed_quality = nil, 0, false, 0, 0
mp.register_script_message("livehub-playback-quality", function(value) quality = tonumber(value) or 0 end)

local function playback_phase(value)
    local actual = value == "playing" and quality or confirmed_quality
    if phase == value and confirmed_quality == actual then return end
    phase, confirmed_quality = value, actual
    sequence = sequence + 1
    if value == "playing" then played = true end
    local f = io.open(state .. ".playback" .. (sequence % 2), "wb")
    if not f then return end
    f:write(string.format("v2 %d %d %s %d %d\n", pid, sequence, phase, played and 1 or 0, confirmed_quality))
    f:close()
end
local function number(property, scale, format, signed)
    local value = mp.get_property_number(property)
    if not value or value ~= value or math.abs(value) == math.huge or (not signed and value < 0) then return "-" end
    return string.format(format, value * scale)
end
local function sample()
    local now = os.time()
    local values = {"-", "-", "-", "-"}
    if loaded and not mp.get_property_native("idle-active") then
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
        elseif mp.get_property_native("idle-active") or not loaded then mode = "idle"
        elseif mp.get_property_native("paused-for-cache") then mode = "buffering" end
        f:write(string.format("v3 %d %d %s %s %s %s %d\n", now, pid, table.concat(values, " "),
            loaded and phase == "playing" and "playing" or "waiting",
            number("time-pos", 1000, "%.0f"), mode, generation))
        f:close()
    end
end
playback_phase("waiting")
mp.register_event("start-file", function()
    quality, loaded, generation = 0, false, generation + 1
    playback_phase("loading")
    sample()
end)
mp.register_event("file-loaded", function()
    loaded = true
    sample()
end)
mp.register_event("playback-restart", function()
    if not loaded then return end
    for _, track in ipairs(mp.get_property_native("track-list") or {}) do
        if track.selected and (track.type == "audio" or track.type == "video") then
            playback_phase("playing")
            sample()
            return
        end
    end
end)
mp.register_event("end-file", function(event)
    loaded = false
    if event.reason == "error" or event.reason == "eof" then playback_phase("retrying")
    else playback_phase("ended") end
    sample()
end)
mp.add_periodic_timer(1, sample)
-- The launcher only writes this file when the Windows playback endpoint changes.
local route_sequence = 0
local function follow_default_audio_device()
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
mp.add_periodic_timer(0.5, follow_default_audio_device)
mp.register_event("shutdown", function()
    os.remove(state .. ".metrics0")
    os.remove(state .. ".metrics1")
end)
