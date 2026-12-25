-- Keep the bundled stats pages, formatting, key bindings and close timers.
local mp = require "mp"
local prop = "vo-presentation-delay"
local read = mp.get_property_number
local observe = mp.observe_property
local redraw
mp.observe_property = function(name, kind, callback)
    if name == "osd-height" then redraw = callback end
    return observe(name, kind, callback)
end
require "@stats.lua"
mp.observe_property = observe
if not redraw then return end

-- Some Windows D3D11 fullscreen paths stop supplying DXGI frame statistics.
-- A one-pixel notch permits composition without resizing the swapchain.
local function windows_region()
    local ffi = require "ffi"
    if ffi.os ~= "Windows" then return end
    ffi.cdef[[
        typedef struct { long left, top, right, bottom; } stats_window_rect;
        int __stdcall GetWindowRect(void *, stats_window_rect *);
        unsigned long __stdcall GetWindowThreadProcessId(void *, unsigned long *);
        int __stdcall GetWindowRgn(void *, void *);
        int __stdcall SetWindowRgn(void *, void *, int);
        void * __stdcall CreateRectRgn(int, int, int, int);
        int __stdcall CombineRgn(void *, void *, void *, int);
        int __stdcall EqualRgn(void *, void *);
        int __stdcall DeleteObject(void *);
    ]]
    local user, gdi = ffi.load("user32"), ffi.load("gdi32")
    local pid = read("pid")
    local window, shape
    local function own_window(hwnd)
        local owner = ffi.new("unsigned long[1]")
        return user.GetWindowThreadProcessId(hwnd, owner) ~= 0 and tonumber(owner[0]) == pid
    end
    local function restore()
        if not shape then return end
        local current = gdi.CreateRectRgn(0, 0, 0, 0)
        if current ~= nil then
            if own_window(window) and user.GetWindowRgn(window, current) > 0
                and gdi.EqualRgn(current, shape) ~= 0 then
                user.SetWindowRgn(window, nil, 1)
            end
            gdi.DeleteObject(current)
        end
        gdi.DeleteObject(shape)
        window, shape = nil, nil
    end
    local function apply()
        local id = read("window-id")
        if not id or id == 0 or shape then return false end
        local hwnd = ffi.cast("void *", id)
        local rect = ffi.new("stats_window_rect[1]")
        if not own_window(hwnd) or user.GetWindowRect(hwnd, rect) == 0 then return false end
        local w, h = rect[0].right - rect[0].left, rect[0].bottom - rect[0].top
        if w < 2 or h < 2 then return false end
        local full = gdi.CreateRectRgn(0, 0, w, h)
        local corner = gdi.CreateRectRgn(0, 0, 1, 1)
        local copy = gdi.CreateRectRgn(0, 0, 0, 0)
        local applied = false
        -- Respect an existing region. Windows owns full after a successful set.
        if full ~= nil and corner ~= nil and copy ~= nil and user.GetWindowRgn(hwnd, copy) == 0
            and gdi.CombineRgn(full, full, corner, 4) ~= 0
            and gdi.CombineRgn(copy, full, nil, 5) ~= 0 and user.SetWindowRgn(hwnd, full, 1) ~= 0 then
            window, shape = hwnd, copy
            applied = true
        end
        if corner ~= nil then gdi.DeleteObject(corner) end
        if not applied then
            if full ~= nil then gdi.DeleteObject(full) end
            if copy ~= nil then gdi.DeleteObject(copy) end
        end
        return applied
    end
    return {apply = apply, restore = restore}
end

local supported, region = pcall(windows_region)
if not supported then region = nil end
local queried, needs_redraw, missing_since, attempted, give_up_at
local function reset()
    if region then region.restore() end
    missing_since, attempted, give_up_at = nil, false, nil
end
local function can_compose()
    return region and mp.get_property_native("fullscreen")
        and mp.get_property("current-gpu-context") == "d3d11"
        and not mp.get_property_native("display-sync-active")
        and not mp.get_property_native("pause")
        and not mp.get_property_native("d3d11-exclusive-fs")
        and mp.get_property_native("d3d11-flip") and read("d3d11-sync-interval") == 1
end
local check = mp.add_periodic_timer(0.12, function()
    if read(prop) ~= nil then
        missing_since, give_up_at = nil, nil
        if needs_redraw then redraw() end
        return
    end
    local now = mp.get_time()
    missing_since = missing_since or now
    if not attempted and now - missing_since >= 0.24 and can_compose() then
        attempted = true
        if region.apply() then
            give_up_at = now + 1.5
            needs_redraw = true
        end
    elseif give_up_at and now >= give_up_at then
        region.restore()
        give_up_at = nil
    end
end)
check:kill()

-- Only a rendered timing page asks for this property. Closing it or rendering
-- another page stops the check and restores the normal window immediately.
mp.get_property_number = function(name, ...)
    local value, err = read(name, ...)
    if name == prop then
        queried, needs_redraw = true, value == nil
    end
    return value, err
end
local function close_page()
    check:kill()
    reset()
    needs_redraw = false
end
local function page_output(text)
    if queried and text ~= "" then
        if not check:is_enabled() then check:resume() end
    elseif check:is_enabled() then
        close_page()
    end
    queried = false
end
local message, overlay = mp.osd_message, mp.set_osd_ass
mp.osd_message = function(text, ...)
    page_output(text)
    return message(text, ...)
end
mp.set_osd_ass = function(w, h, text)
    page_output(text)
    return overlay(w, h, text)
end
for _, name in ipairs({"fullscreen", "osd-width", "osd-height", "display-sync-active", "pause", "window-id"}) do
    observe(name, "native", reset)
end
mp.register_event("end-file", close_page)
mp.register_event("shutdown", close_page)
