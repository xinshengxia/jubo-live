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

-- Opt-in telemetry only. The stock reader is specific to one shinchiro
-- executable. See THIRD_PARTY_NOTICES.md for the referenced mpv structures.
-- It reads this player's own timing records, never changes playback scheduling
-- and never reports its comparison as a native presentation-delay property.
local function create_feedback_reader()
    local ffi = require 'ffi'
    if ffi.os ~= 'Windows' or ffi.arch ~= 'x64' then return end
    local diagnostic = mp.get_opt('jubo-qpc-diagnostics') == 'yes'
    local expected = '96339A3869BDBAEB4DDE87BD38BADA73DFDD7AC36A9B8B3139A27D947E5DC1F0'

    local expected_version = 'mpv v0.42.0-269-gafd386480'
    if mp.get_property('mpv-version') ~= expected_version then
        mp.msg.warn('QPC disabled: different mpv version')
        return
    end
    ffi.cdef[[
        typedef struct { uint32_t id, pr, sr; int64_t qpc, gpu; uint32_t mode, duration; } timing_stats;
        typedef struct { uint32_t a; uint16_t b,c; uint8_t d[8]; } timing_guid;
        typedef int32_t (__stdcall *timing_query)(void *, const timing_guid *, void **);
        void __stdcall IUnknown_AtomicRelease(void **);
        typedef int32_t (__stdcall *timing_last)(void *, uint32_t *);
        typedef int32_t (__stdcall *timing_stats_fn)(void *, timing_stats *);
        void * __stdcall GetCurrentProcess(void);
        int __stdcall ReadProcessMemory(void*,const void*,void*,size_t,size_t*);
        void * __stdcall GetModuleHandleA(const char *);
        int __stdcall GetModuleHandleExA(unsigned long, const void*, void **);
        uint32_t __stdcall GetModuleFileNameW(void*,uint16_t*,uint32_t);
        int __stdcall WideCharToMultiByte(uint32_t,uint32_t,const uint16_t*,int,char*,int,void*,void*);
        int __stdcall QueryPerformanceFrequency(int64_t*);
        int __stdcall QueryPerformanceCounter(int64_t*);
    ]]
    assert(ffi.sizeof('timing_stats')==40)
    local k=ffi.load('kernel32')
    local shell=ffi.load('shlwapi')
    assert(shell.IUnknown_AtomicRelease)
    local self=k.GetCurrentProcess()
    local path=ffi.new('uint16_t[32768]')
    local n=k.GetModuleFileNameW(nil,path,32768)
    assert(n>0 and n<32768)
    local utf=ffi.new('char[131072]')
    local m=k.WideCharToMultiByte(65001,0,path,n,utf,131072,nil,nil)
    assert(m>0)
    local verified, checked = false, false
    mp.command_native_async({name='subprocess',args={
        (os.getenv('SystemRoot') or 'C:/Windows')..'/System32/certutil.exe',
        '-hashfile',ffi.string(utf,m),'SHA256'},capture_stdout=true,capture_stderr=true,playback_only=false},
        function(ok,r)
            checked = true
            if ok and r and r.status == 0 then
                for line in (r.stdout or ''):gmatch('[^\r\n]+') do
                    if line:gsub('%s+', ''):upper() == expected then verified = true end
                end
            end
            if not verified then mp.msg.warn('QPC disabled: executable hash not verified')
            elseif diagnostic then print('QPC-DBG executable verified') end
        end)
    local _,u=debug.getupvalue(mp.get_time,1)
    assert(type(u)=='userdata')
    local ctx=tonumber(ffi.cast('uintptr_t',u))
    local buf=ffi.new('uintptr_t[1]')
    local function snapshot(addr,out,bytes)
        return addr>=65536 and addr<2^47 and k.ReadProcessMemory(self,ffi.cast('const void*',addr),out,bytes,nil)~=0
    end
    local function ptr(addr)
        if snapshot(addr,buf,8) then return tonumber(buf[0]) end
        return 0
    end
    local module=ffi.new('void*[1]')
    local function dxgi(addr)
        return addr>65535 and k.GetModuleHandleExA(6,ffi.cast('const void*',addr),module)~=0 and
            module[0]~=nil and module[0]==k.GetModuleHandleA('dxgi.dll')
    end
    local function method(tbl,index,ctype)
        local f=ptr(tbl+index*8)
        if not dxgi(f) then return end
        return ffi.cast(ctype,f)
    end
    local function inspect()
        -- Offsets come from the pinned upstream structures on Win64.
        local core=ptr(ctx+48)
        if core==0 or ptr(core+552)==0 then return end
        local vo=ptr(core+560)
        if vo==0 then return end
        local priv,internal=ptr(vo+16),ptr(vo+72)
        local ra=ptr(priv+8)
        if internal==0 or ra==0 or ptr(ra)~=vo then return end
        local swap,context=ptr(ra+64),ptr(ra+80)
        if context==0 or swap==0 or ptr(swap)~=ra or ptr(swap+8)~=context then return end
        local obj=ptr(context+48)
        local tableptr=ptr(obj)
        if not dxgi(tableptr) then return end
        local query=method(tableptr,0,'timing_query')
        local last=method(tableptr,17,'timing_last')
        local stat=method(tableptr,16,'timing_stats_fn')
        if not query or not last or not stat then return end
        return {vo=vo,core=core,internal=internal,ra=ra,priv=priv,context=context,obj=obj,tbl=tableptr,
                sc=ffi.cast('void*',obj),query=query,last=last,stat=stat}
    end
    local function same(v)
        return ptr(ctx+48)==v.core and ptr(v.core+560)==v.vo and ptr(v.vo+72)==v.internal
            and ptr(v.vo+16)==v.priv and ptr(v.priv+8)==v.ra and ptr(v.ra+80)==v.context
            and ptr(v.context+48)==v.obj and ptr(v.obj)==v.tbl
    end
    local media_id=ffi.new('timing_guid[1]',{{0xdd95b90b,0xf05f,0x4f6a,{0xbd,0x65,0x25,0xbf,0xb2,0x64,0xbd,0x84}}})
    local freq,clock=ffi.new('int64_t[1]'),ffi.new('int64_t[1]')
    assert(k.QueryPerformanceFrequency(freq)~=0)
    local hz=tonumber(freq[0])
    local function qpc()
        k.QueryPerformanceCounter(clock)
        return tonumber(clock[0])
    end
    local function calibrate()
        local best,offset=1e10,nil
        for i=1,8 do
            local a=qpc()
            local rel=mp.get_time()
            local b=qpc()
            if b>=a and b-a<best then
                best=b-a
                offset=(a+b)*.5/hz-rel
            end
        end
        if best/hz<.00005 then return offset end
    end
    local a,b,media=ffi.new('uint32_t[1]'),ffi.new('uint32_t[1]'),ffi.new('void*[1]')
    local normal,other=ffi.new('timing_stats[1]'),ffi.new('timing_stats[1]')

    local ring=ffi.new('int64_t[31]')

    local next_check, stable_at = 0, 0
    local accepting = not mp.get_property_native('idle-active', true)
    local v,offset,last_id,last_stamp,good,latest,when
    local function reset()
        stable_at = mp.get_time() + 0.16
        v,offset,last_id,last_stamp,good,latest,when=nil,nil,nil,nil,0,nil,nil
    end
    reset()
    mp.add_hook('on_unload',1,function() accepting=false;reset() end)
    mp.register_event('start-file',function() accepting=false;reset() end)
    mp.register_event('file-loaded',function() accepting=true;reset() end)
    mp.register_event('playback-restart',function() accepting=true;reset() end)
    mp.register_event('end-file',function() accepting=false;reset() end)
    mp.register_event('shutdown',function() accepting=false;reset() end)
    mp.register_event('video-reconfig',reset)
    for _,name in ipairs({'fullscreen','pause','seeking','display-sync-active','window-id','current-vo','current-gpu-context'}) do
        mp.observe_property(name,'native',reset)
    end
    local function eligible()
        return accepting and verified and mp.get_property_native('fullscreen')
           and mp.get_property('current-vo')=='gpu-next' and mp.get_property('current-gpu-context')=='d3d11'
           and not mp.get_property_native('d3d11-exclusive-fs') and mp.get_property_native('d3d11-flip')
           and mp.get_property_number('d3d11-sync-interval')==1 and not mp.get_property_native('display-sync-active')
           and not mp.get_property_native('pause') and not mp.get_property_native('seeking')
           and not mp.get_property_native('paused-for-cache') and not mp.get_property_native('idle-active')
    end
    local function query_stats(v)
        local mt = ptr(tonumber(ffi.cast('uintptr_t', media[0])))
        local read_media = method(mt, 3, 'timing_stats_fn')
        return read_media and v.last(v.sc, a) == 0 and v.stat(v.sc, normal) == 0
            and read_media(media[0], other) == 0 and v.last(v.sc, b) == 0
    end
    local function poll()
        if mp.get_time() < math.max(next_check, stable_at) then return end
        if not eligible() or (not diagnostic and read(prop)~=nil) then
            reset();next_check=mp.get_time()+.07;return
        end
        if not v then
            v=inspect()
            offset=calibrate()
            if not v or not offset then reset();return end
        end
        if not same(v) then reset();return end

        local count=ptr(v.internal+440)
        if count<2 or count>2^50 then return end
        -- The media reference is held only across the read-only DXGI queries.
        if not same(v) or v.query(v.sc,media_id,media)~=0 or media[0]==nil then reset();return end
        -- Hold the media interface only for the query. Release even on an
        -- unexpected vtable or a Lua error. The helper clears the slot too.
        local ok, valid = pcall(query_stats, v)
        shell.IUnknown_AtomicRelease(media)
        if not ok then error(valid) end
        if not valid or a[0] ~= b[0] then return end
        local st,sm=normal[0],other[0]
        if not snapshot(v.internal+200,ring,248) or tonumber(ring[30])~=count
            or ptr(v.internal+440)~=count or not same(v) then return end
        local submit,id,stamp=tonumber(a[0]),tonumber(st.id),tonumber(st.qpc)
        if diagnostic and (not last_id or id~=last_id) then
            print(string.format('QPC-SNAP %d %d %d %d %d %d %d %.0f',count,submit,id,sm.mode,st.pr,st.sr,sm.id,stamp))
        end
        if sm.mode~=1 or st.pr~=0 or st.sr~=0 or sm.pr~=0 or sm.sr~=0 then reset();next_check=mp.get_time()+.05;return end
        if sm.id~=st.id or sm.qpc~=st.qpc or stamp<=0 then return end
        if count~=submit then return end
        local age=submit-id
        if id==0 or age<0 or age>=10 or count<=age then reset();return end
        if last_id==id and last_stamp==stamp then return end
        if last_id and (id<=last_id or stamp<=last_stamp) then reset();return end
        local index=((count-1-age)%10)*3
        local sent,pts=tonumber(ring[index]),tonumber(ring[index+1])
        local at=stamp/hz-offset
        local now=mp.get_time()
        if sent<=0 or pts<=0 or sent/1e9>at or at-sent/1e9>.25 or at>now+.00001 or now-at>.25 then
            reset();return
        end
        last_id,last_stamp=id,stamp
        good=good+1
        if good<3 then return end
        latest=at-pts/1e9;when=now
        if diagnostic then
            print(string.format('QPC-LUA %d %d %d %.0f %.0f %.0f %.0f %.0f %d',
                count,submit,id,stamp,sent,pts,at*1e9,latest*1e9,sm.mode))
        end
        return latest
    end
    local function current()
        if when and mp.get_time()-when<.115 and accepting and verified then return latest end
    end
    return {poll=poll,current=current,reset=reset,failed=function() return checked and not verified end}
end

local supported, region = pcall(windows_region)
if not supported then region = nil end
local message, overlay = mp.osd_message, mp.set_osd_ass
local queried, needs_redraw, missing_since, attempted, give_up_at
local requested = mp.get_opt("jubo-qpc") == "yes"
local reader, reader_tried, sample, check

-- The built-in persistent page observes the native sync properties; a
-- temporary page reads them once. Never mix native and QPC sample windows.
local sync_observer
local unobserve = mp.unobserve_property
mp.observe_property = function(name, kind, cb)
    if name == prop then sync_observer = cb end
    return observe(name, kind, cb)
end
mp.unobserve_property = function(cb)
    if cb == sync_observer then sync_observer = nil end
    return unobserve(cb)
end
local sample_window, head, count = {}, 0, 0
local function record(value)
    if not sync_observer then return end
    local now = mp.get_time()
    if count > 0 and now - sample_window[head].time >= 0.115 then count = 0 end
    head = head % 640 + 1
    sample_window[head] = {time = now, value = value}
    count = math.min(count + 1, 640)
end
local function format_qpc(value)
    local now = mp.get_time()
    local until_time, total, mean, squares = now, 0, 0, 0
    if sync_observer then
        for i = 1, count do
            local row = sample_window[(head - i) % 640 + 1]
            local span = until_time - math.max(row.time, now - 5)
            if span > 0 then
                local diff = row.value - mean
                total = total + span
                mean = mean + diff * span / total
                squares = squares + span * diff * (row.value - mean)
            end
            if row.time <= now - 5 then break end
            until_time = row.time
        end
    end
    if total > 0 and count > 1 then
        return string.format("%+.2f ±%.2f ms", mean * 1000, math.sqrt(math.max(0, squares / total)) * 1000)
    end
    return string.format("%+.2f ms", value * 1000)
end
local function compiled_qpc()
    return mp.get_property_native("options/d3d11-overlay-qpc-stats", false)
end
local function stop_sampling()
    count = 0
    if sample then sample:kill() end
    if reader then reader.reset() end
end
local function reset()
    local repaint = sample and sample:is_enabled()
    stop_sampling()
    if region then region.restore() end
    missing_since, attempted, give_up_at = nil, false, nil
    if check and check:is_enabled() then
        needs_redraw = true
        if repaint then redraw() end
    end
end
local function can_compose()
    return region and mp.get_property_native("fullscreen")
        and mp.get_property("current-gpu-context") == "d3d11"
        and not mp.get_property_native("display-sync-active")
        and not mp.get_property_native("pause")
        and not mp.get_property_native("seeking")
        and not mp.get_property_native("paused-for-cache")
        and not mp.get_property_native("d3d11-exclusive-fs")
        and mp.get_property_native("d3d11-flip") and read("d3d11-sync-interval") == 1
end
local function disable_reader()
    requested = false
    stop_sampling()
    reader = nil
    message("当前构建不支持 QPC 计时，已恢复普通统计", 2)
end
local function start_sampling()
    if not reader_tried then
        reader_tried = true
        local ok, instance = pcall(create_feedback_reader)
        if ok then reader = instance end
    end
    if not reader or reader.failed() then
        disable_reader()
        return
    end
    if not sample:is_enabled() then sample:resume() end
end
-- Read only while the user has requested QPC, the timing page is visible
-- and native timing is missing. The ordinary i/I path does not hash the
-- executable, start a high-frequency timer or inspect player structures.
sample = mp.add_periodic_timer(0.008, function()
    if not requested or not check:is_enabled() or not reader then
        stop_sampling()
        return
    end
    if reader.failed() then disable_reader(); return end
    local ok, value = pcall(reader.poll)
    if not ok then disable_reader(); return end
    if value ~= nil then
        record(value)
        if needs_redraw then redraw() end
    end
end)
sample:kill()

check = mp.add_periodic_timer(0.12, function()
    if read(prop) ~= nil then
        if sample:is_enabled() then
            stop_sampling()
            needs_redraw = true
        end
        missing_since, give_up_at = nil, nil
        if needs_redraw then redraw() end
        return
    end
    -- A player with built-in QPC support owns its own display and samples.
    if compiled_qpc() then
        if needs_redraw and read("vo-presentation-delay-qpc") ~= nil then redraw() end
        return
    end
    local now = mp.get_time()
    missing_since = missing_since or now
    if requested then
        if can_compose() and mp.get_property("current-vo") == "gpu-next" then
            start_sampling()
            if reader and not needs_redraw and reader.current() == nil then redraw() end
        elseif sample:is_enabled() then stop_sampling() end
        return
    end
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

mp.get_property_number = function(name, ...)
    local value, err = read(name, ...)
    if name == prop then
        queried, needs_redraw = true, value == nil
    elseif name == "vo-presentation-delay-qpc" and value ~= nil then
        needs_redraw = false
    end
    return value, err
end
local function close_page()
    check:kill()
    reset()
    queried, needs_redraw = false, false
end
-- Keep native graph history separate. Attach the verified QPC result
-- to the A-V line without feeding it to the native delay or its rolling mean.
local function with_qpc(text, value)
    local start = text:match("^.*()A%-V:")
    if not start then return text end
    local _, pos = text:find(" ms", start, true)
    if not pos or pos - start > 140 then return text end
    return text:sub(1, pos) .. "    Presentation (QPC Lua): " .. format_qpc(value)
        .. text:sub(pos + 1)
end
local function page_output(text)
    if queried and text ~= "" then
        if not check:is_enabled() then check:resume() end
        if needs_redraw and requested and reader then
            local value = reader.current()
            if value ~= nil then
                text = with_qpc(text, value)
                needs_redraw = false
            end
        end
    elseif check:is_enabled() then
        close_page()
    end
    queried = false
    return text
end
mp.osd_message = function(text, ...)
    return message(page_output(text), ...)
end
mp.set_osd_ass = function(w, h, text)
    return overlay(w, h, page_output(text))
end
for _, name in ipairs({"fullscreen", "osd-width", "osd-height", "display-sync-active", "pause",
                        "window-id", "current-vo", "current-gpu-context", "seeking", "paused-for-cache"}) do
    observe(name, "native", reset)
end
mp.register_event("end-file", close_page)
mp.register_event("shutdown", close_page)

-- A regular binding allows user input.conf to take priority.
mp.add_key_binding("Ctrl+i", "jubo-toggle-qpc", function()
    if compiled_qpc() then
        mp.commandv("script-binding", "stats/display-stats-toggle")
        return
    end
    requested = not requested
    reset()
    if requested and not check:is_enabled() then
        mp.commandv("script-binding", "stats/display-page-1-toggle")
    else
        if check:is_enabled() then redraw() end
        message(requested and "完整全屏 QPC 计时已开启" or "已恢复普通统计", 1.2)
    end
end)
