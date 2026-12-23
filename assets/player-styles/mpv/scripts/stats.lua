-- Adapter for mpv's bundled stats, using that exact build's UI and bindings.
-- A D3D swapchain can lose presentation feedback briefly on start or resize.
-- Refresh an open page once real feedback arrives. Never supply a substitute.
local mp = require "mp"
local read, observe = mp.get_property_number, mp.observe_property
local redraw, pending
local prop = "vo-presentation-delay"

-- stats' scale callback redraws the current page only while it is visible.
-- Capture it only during initialization, leaving all observers intact.
mp.observe_property = function(name, kind, callback)
    if name == "osd-height" then redraw = callback end
    return observe(name, kind, callback)
end
require "@stats.lua"
mp.observe_property = observe
if not redraw then return end

local function cancel()
    if pending then pending:kill() end
    pending = nil
end
mp.register_event("end-file", cancel)

mp.get_property_number = function(name, ...)
    if name ~= prop then return read(name, ...) end
    local value, err = read(name, ...)
    if value ~= nil then
        cancel()
    elseif not pending and not mp.get_property_native("display-sync-active") then
        local deadline = mp.get_time() + 4
        pending = mp.add_periodic_timer(0.04, function()
            if mp.get_time() >= deadline or mp.get_property_native("display-sync-active") then
                cancel()
            elseif read(prop) ~= nil then
                cancel()
                redraw()
            end
        end)
    end
    return value, err
end
