-- Publish only player counters. Alternating slots keep one complete sample
-- available while the other is being written, including on Windows.
local mp = require "mp"
local state = (mp.get_property_native("options/script-opts") or {}).live_title_state_file
if not state or state == "" then return end
local pid = mp.get_property_number("pid")
if not pid then return end
local loaded = false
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
        f:write(string.format("v1 %d %d %s\n", now, pid, table.concat(values, " ")))
        f:close()
    end
end
playback_phase("waiting")
mp.register_event("start-file", function()
    quality = 0
    playback_phase("loading")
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
mp.register_event("shutdown", function()
    os.remove(state .. ".metrics0")
    os.remove(state .. ".metrics1")
end)
