namespace SiloPlayer.Tests;

/// <summary>The live channel's controls and cover: the real script in the bundled mpv.</summary>
public sealed partial class MpvOscRuntimeTests
{
    private const string LiveHarness = """
        handlers, keys, sent, now = {}, {}, {}, 100
        local register = mp.register_script_message
        mp.register_script_message = function(name, fn) handlers[name] = fn; return register(name, fn) end
        local bind = mp.add_key_binding
        mp.add_key_binding = function(key, name, fn, flags)
            if key == 'I' then keys[key] = fn end
            return bind(key, name, fn, flags)
        end
        local add = mp.add_forced_key_binding
        mp.add_forced_key_binding = function(key, name, fn, flags) keys[name] = fn; return add(key, name, fn, flags) end
        local native = mp.get_property_native
        mp.get_property_native = function(name, fallback)
            if name == 'mouse-pos' then return {x=-1, y=-1} end
            return native(name, fallback)
        end
        bitmaps = {}
        local command_native = mp.command_native
        mp.command_native = function(what)
            if type(what) == 'table' and what.name == 'overlay-add' then bitmaps[what.id] = what; return end
            if type(what) == 'table' and what.name == 'overlay-remove' then bitmaps[what.id] = nil; return end
            return command_native(what)
        end
        local commandv = mp.commandv
        mp.commandv = function(...)
            local args = {...}
            if args[1] == 'script-message' then sent[#sent + 1] = table.concat(args, ' ', 2) return end
            return commandv(...)
        end
        """;

    // A channel on, with everything there is to say of it.
    private const string LiveSetup = """
        local s, json = osc_test_state, require('mp.utils')
        local live = s.live_tv
        -- From here on: mpv's own timers go by the same clock.
        mp.get_time = function() return now end
        s.osc_disabled = false
        local function hud(more)
            local data = {number='5.1', name='Harbour One', monogram='HO', tile='2563EB', edge='', program='The Lighthouse (2024)', badge='LIVE',
                badge_live=true, times='9:00 PM - 9:30 PM CET', episode='S2:E6', left='12m left', unlisted='', next_label='Up next', next_time='9:30 PM',
                next_title='Evening News', next_room=true, up=true, down=false, favorite='off', guide=true, channels=false,
                live='Live', live_text='LIVE', golive_text='GO TO LIVE', guide_text='Full Guide', channels_text='Channels', buttons={}}
            for key, value in pairs(more or {}) do data[key] = value end
            handlers['osc-live-set'](json.format_json(data))
        end
        -- The timeline: at live with half an hour behind it, unless the test says otherwise.
        local function bar(more)
            local data = {seekable=true, at_live=true, can_go_closer=false, back=true, forward=false, behind=0, clock='', available=1794, span=1794}
            for key, value in pairs(more or {}) do data[key] = value end
            handlers['osc-live-bar'](json.format_json(data))
        end
        local function cover(more)
            local data = {on=true, busy=false, title='', detail='', status='', retry=''}
            for key, value in pairs(more or {}) do data[key] = value end
            handlers['osc-live-cover'](json.format_json(data))
        end
        local function shown(seconds) now = now + (seconds or 0) s.current_alpha, s.target_alpha, s.visible = 1, 1, true osc_test_tick() end
        local function press(name)
            local r = assert(s.layout[name], name .. ' is not laid out')
            sent = {}
            handlers['osc-mouse-down'](r.x + r.w / 2, r.y + r.h / 2)
            handlers['osc-mouse-up'](r.x + r.w / 2, r.y + r.h / 2)
            handlers['osc-video-click'](r.x + r.w / 2, r.y + r.h / 2)
            now = now + 1
            return table.concat(sent, '|')
        end
        local function has(text, what) return text:find(what, 1, true) ~= nil end
        """;

    private static string Live(string test, int width = 1440, int height = 900)
        => CaptureStats(1920, 1080, 1920, 1080, false, setup: LiveSetup + "\n" + test + "\nmp.set_property('user-data/live', 'passed')",
            rawAss: true, windowWidth: width, windowHeight: height, resultProperty: "user-data/live", beforeScript: LiveHarness);

    [Theory]
    [InlineData(3840, 2160)]
    [InlineData(1440, 900)]
    [InlineData(1000, 640)]
    [InlineData(620, 480)]
    public void TheLiveHudFitsAndItsPartsDoNotOverlap(int width, int height) => Assert.Equal("passed", Live("""
        hud({buttons={{id='captions', icon='captions', on=true, enabled=true}}})
        cover({on=false}) live.cover_alpha = 0
        shown(1)
        local L = s.layout
        for name, r in pairs(L) do
            if type(r) == 'table' and r.w then
                assert(r.x >= 0 and r.y >= 0 and r.x + r.w <= s.osd_width + 1 and r.y + r.h <= s.osd_height + 1, name .. ' leaves the window')
            end
        end
        local order = {'btn_play', 'btn_live_back', 'btn_live_forward', 'btn_volume', 'btn_live_extra_1', 'btn_fullscreen'}
        for i = 2, #order do assert(L[order[i]].x >= L[order[i-1]].x + L[order[i-1]].w, order[i] .. ' overlaps') end
        order = {'btn_exit', 'btn_live_star', 'btn_live_down', 'btn_live_up', 'btn_live_guide'}
        for i = 2, #order do assert(L[order[i]].x >= L[order[i-1]].x + L[order[i-1]].w, order[i] .. ' overlaps') end
        assert(L.btn_minimize == nil and L.btn_quality == nil and L.btn_more == nil and L.seek_bar == nil, 'a library control is there')
        assert(L.btn_live_list == nil, 'the channel list has no button without a list')
        assert(L.live_bar.x2 < L.btn_live.x and L.btn_live.y + L.btn_live.h <= L.btn_play.y + 1, 'the bar and the rows overlap')
        local ass = s.osc_overlay.data
        for _, text in ipairs({'Harbour One', 'The Lighthouse (2024)', 'LIVE', 'S2:E6', 'Up next', 'Evening News'}) do assert(has(ass, text), text .. ' is not drawn') end
        assert(has(ass, 'Exit') == (s.osd_width >= 768) and has(ass, 'Full Guide') == (s.osd_width >= 768), 'labels follow the width')
        """, width, height));

    [Fact]
    public void EveryLiveControlSaysWhatItIs() => Assert.Equal("passed", Live("""
        hud({channels=true, buttons={{id='info', icon='info', enabled=true}}})
        cover({on=false}) live.cover_alpha = 0
        shown(1)
        for name, message in pairs({btn_live_star='silo-live-favorite', btn_live_up='silo-live-channel up', btn_live_guide='silo-live-guide',
            btn_live_list='silo-live-list', btn_play='silo-pause-toggle', btn_fullscreen='silo-fullscreen-toggle', btn_live_extra_1='silo-live-button info',
            btn_exit='silo-exit'}) do
            local got = press(name)
            assert(got == message, name .. ' said ' .. got)
        end
        -- A way that leads nowhere is dimmed, not gone; at live the pill does nothing.
        assert(press('btn_live_down') == '' and press('btn_live') == '', 'a dimmed control answered')
        assert(press('btn_live_back') == '' and press('btn_live_forward') == '', 'a skip without a window')
        bar({seekable=false, at_live=false, back=false}) shown()
        assert(press('btn_live') == 'silo-live-golive', 'the way back to live')
        sent = {}
        handlers['osc-video-click'](700, 400)
        assert(table.concat(sent, '|') == 'silo-pause-toggle', 'a click on the picture plays and pauses')
        """));

    [Fact]
    public void TheLiveKeysChangeChannelsAndLeaveTheLibrarysAlone() => Assert.Equal("passed", Live("""
        local function key(name) sent = {} keys[name]() return table.concat(sent, '|') end
        -- Without a channel they are nobody's.
        assert(key('silo-channel-up') == '' and key('silo-go-live') == '', 'a channel key without a channel')
        hud() cover({on=false}) live.cover_alpha = 0 shown(1)
        assert(key('silo-channel-up') == 'silo-live-channel up false' and key('silo-channel-down') == 'silo-live-channel down false', 'Page Up and Down')
        sent = {}
        handlers['osc-channel-key']('up', 'true')
        assert(sent[1] == 'silo-live-channel up true', 'a held key says that it is held')
        assert(key('silo-go-live') == 'silo-live-golive' and key('silo-menu-end') == 'silo-live-golive', 'L and End')
        assert(key('silo-play-pause-space') == 'silo-pause-toggle', 'Space')
        assert(key('silo-seek-back') == 'silo-live-skip back' and key('silo-seek-fwd') == 'silo-live-skip forward', 'the arrows')
        assert(key('silo-captions-toggle') == 'silo-live-button captions' and key('silo-captions-toggle-shift') == 'silo-live-button captions', 'C')
        for _, name in ipairs({'silo-subtitle-cycle-forward', 'silo-menu-home'}) do
            assert(key(name) == '', name .. ' does something')
        end
        assert(key('silo-window-minimize') == 'silo-minimize', 'N docks the channel')
        handlers['osc-toggle-stats']()
        assert(not s.stats_visible, 'the library playback info opened')
        assert(key('silo-menu-escape') == 'silo-escape-unhandled', 'Escape leaves')
        """));

    [Fact]
    public void AnUnchangedCoverLaysOutLateProgramAndReasonUpdates() => Assert.Equal("passed", Live("""
        hud({program='', times=''})
        local data = {title='Unavailable', detail='Waiting'}
        cover(data) shown()
        assert(#live.column.next == 0)
        data.next_label, data.next_time, data.next_title = 'Up next', '21:00', 'Night Train'
        cover(data) shown()
        assert(has(live.cover_overlay.data, 'Night Train'))
        data.next_time = '9:00 PM'
        cover(data) shown()
        assert(has(live.cover_overlay.data, '9:00 PM') and not has(live.cover_overlay.data, '21:00'))
        data.reason = 'Source unavailable'
        cover(data) shown()
        assert(has(live.cover_overlay.data, 'Source unavailable'))
        data.next_title = ''
        cover(data) shown()
        assert(#live.column.next == 0 and not has(live.cover_overlay.data, 'Night Train'))
        """));

    [Fact]
    public void TheCoverStaysPutFromStateToStateAndTheControlsStayOnIt() => Assert.Equal("passed", Live("""
        hud({program='', times=''})
        cover({busy=true, status='Tuning'})
        -- In the frame after the press, over all of the picture.
        assert(live.cover_overlay.data:find('Tuning', 1, true) and live.cover_overlay.data:find('Harbour One', 1, true), 'the cover is not there at once')
        shown()
        local x, y, message = live.column.tile_x, live.column.tile_y, live.column.message_y
        local bar = s.layout.live_card.x
        hud() shown()
        cover({busy=true, status='Connecting to the channel'}) shown(1)
        assert(live.column.tile_x == x and live.column.tile_y == y and live.column.message_y == message, 'the cover moved as the program came')
        assert(has(live.cover_overlay.data, 'The Lighthouse (2024)'), 'the program')
        assert(live.progress_overlay.data ~= '', 'a wait that lasts shows a line')
        assert(s.layout.live_card.x == bar, 'the buttons moved')
        assert(not has(s.osc_overlay.data, 'Up next'), 'the head shows under the cover')
        assert(press('btn_live_up') == 'silo-live-channel up', 'the channel can be changed from the cover')
        assert(press('btn_play') == '', 'there is nothing to play yet')
        sent = {} handlers['osc-video-click'](720, 700)
        assert(#sent == 0, 'a click on the cover paused something')

        cover({title='No stream is free', detail='Your account has reached its stream limit. Stop a stream on another device, then try again.', retry='Try again'}) shown(1)
        assert(live.column.tile_y == y, 'a refusal moved the channel')
        assert(live.progress_overlay.data == '', 'a refusal still waits')
        assert(press('btn_live_retry') == 'silo-live-retry', 'Try again')

        shown()
        cover({on=false})
        local alpha = live.cover_alpha
        shown(0.15)
        assert(alpha == 1 and live.cover_alpha > 0.4 and live.cover_alpha < 0.6, 'the cover fades: ' .. tostring(live.cover_alpha))
        shown(0.2)
        assert(live.cover_alpha == 0 and live.cover_overlay.data == '', 'the cover is gone')
        assert(has(s.osc_overlay.data, 'Up next'), 'the head comes with the picture')
        """));

    [Fact]
    public void AShortWaitShowsNoProgressAndOneThroughSeveralCoversIsOne() => Assert.Equal("passed", Live("""
        hud() cover({busy=true, status='Tuning'}) shown(0.2)
        assert(live.progress_overlay == nil or live.progress_overlay.data == '', 'a short wait showed a line')
        cover({busy=true, status='Connecting'}) shown(0.05)
        assert(live.progress_overlay == nil or live.progress_overlay.data == '', 'too early')
        shown(0.1)
        assert(live.progress_overlay.data ~= '', 'the second cover began the wait anew')
        cover({title='The channel stopped'}) shown(1)
        cover({busy=true, status='Connecting'}) shown(0.1)
        assert(live.progress_overlay.data == '', 'a try after a refusal is a new wait')
        """));

    [Fact]
    public void TheLastPictureStandsUnderTheCoverAndGoesWithIt() => Assert.Equal("passed", Live("""
        hud() handlers['osc-live-frame']('scrim') cover({busy=true, status='Tuning'}) shown()
        assert(has(live.cover_overlay.data, '1a&H52&') and bitmaps[22] == nil, 'the frozen picture shows through until it is copied')
        handlers['osc-live-frame']('picture', 'C:/frame.bgra', '640', '400', '2560', '5', '0') shown()
        assert(has(live.cover_overlay.data, '1a&H00&') and bitmaps[22] and bitmaps[22].offset == 4 * 640 * 400 * 4 and bitmaps[22].x == -4 and bitmaps[22].dw == 1448, 'the copy goes past the frame on each side')
        handlers['osc-live-tile']('cover', 'C:/cover.bgra', '96', '5', '0')
        handlers['osc-live-tile']('head', 'C:/head.bgra', '48', '5', '0')
        shown(0.1)
        assert(bitmaps[21] and bitmaps[21].offset < 4 * 96 * 96 * 4 and has(live.cover_overlay.data, 'HO'), 'the logo comes in over the initials')
        shown(0.2)
        assert(bitmaps[21].offset == 4 * 96 * 96 * 4 and not has(live.cover_overlay.data, '}HO'), 'the logo takes their place')
        assert(bitmaps[21].x == live.column.tile_x and bitmaps[21].dw == live.column.tile and bitmaps[20] == nil, 'the logo is where the tile is')
        cover({on=false}) shown(0.15)
        assert(bitmaps[22] and bitmaps[22].offset < 4 * 640 * 400 * 4, 'the copy fades with the cover')
        shown(0.3)
        assert(bitmaps[22] == nil and bitmaps[21] == nil and bitmaps[20], 'the head has the logo now')
        s.current_alpha, s.target_alpha, s.visible = 0, 0, false osc_test_tick()
        assert(bitmaps[20] == nil, 'the logo stayed as the controls went')
        -- A new channel begins with its initials.
        handlers['osc-live-tile']('clear') hud({monogram='GA'}) cover({busy=true, status='Tuning'}) shown()
        assert(bitmaps[21] == nil and has(live.cover_overlay.data, 'GA'), 'the last channel kept its logo')
        """));

    [Fact]
    public void TheHostIsToldWhereTheButtonsAreOnceForEachLayout() => Assert.Equal("passed", Live("""
        local function told() local n, last = 0 for _, message in ipairs(sent) do if message:find('^silo%-live%-layout ') then n, last = n + 1, message end end return n, last end
        hud() cover({busy=true, status='Tuning'}) shown() shown() shown()
        local count, layout = told()
        assert(count == 1 and layout:find('^silo%-live%-layout 1440 900 1%.0000 48 96 32%.0 24%.0 '), tostring(count) .. ' ' .. tostring(layout))
        hud({number='6', name='Garden'}) shown()
        assert(told() == 1, 'a name moved the buttons')
        """));

    [Fact]
    public void AStallShowsARingAndThenWordsOnDark() => Assert.Equal("passed", Live("""
        hud() cover({on=false}) live.cover_alpha = 0
        handlers['osc-live-stall'](json.format_json({ring=true, text=''})) shown(1)
        assert(live.stall_overlay.data ~= '' and live.stall_alpha == 0, 'the ring')
        handlers['osc-live-stall'](json.format_json({ring=true, text='Reconnecting to the channel'})) shown(0.25) shown(0.25)
        assert(has(live.stall_overlay.data, 'Reconnecting') and live.stall_alpha == 1, 'the words')
        handlers['osc-live-stall'](json.format_json({ring=false, text=''})) shown(0.25) shown(0.25)
        assert(live.stall_overlay.data == '', 'it passes')
        """));

    [Fact]
    public void KeyboardFocusGoesThroughWhatCanBePressed() => Assert.Equal("passed", Live("""
        hud() cover({on=false}) live.cover_alpha = 0 shown(1)
        local seen = {}
        for _ = 1, 9 do keys['silo-control-focus-next']() seen[#seen + 1] = s.controller_focus_name end
        assert(table.concat(seen, ' ') == 'btn_play btn_volume volume_slider btn_fullscreen btn_live_star btn_live_up btn_live_guide btn_play btn_volume', table.concat(seen, ' '))
        s.controller_focus_name = 'btn_live_up' sent = {}
        keys['silo-menu-activate']()
        assert(sent[1] == 'silo-live-channel up', tostring(sent[1]))
        cover({title='The channel stopped', retry='Try again'}) shown()
        s.controller_focus_name = nil sent = {}
        keys['silo-control-focus-next']() keys['silo-menu-activate']()
        assert(sent[#sent] == 'silo-live-retry', tostring(sent[#sent]))
        """));

    [Fact]
    public void TheControlsStayWhileThereIsNoPicture() => Assert.Equal("passed", Live("""
        local waits = {}
        mp.add_timeout = function(_, run) waits[#waits + 1] = run return {kill=function() end} end
        s.pause = false
        hud() cover({busy=true, status='Tuning'})
        waits[#waits]()
        assert(s.visible and s.target_alpha == 1, 'they went while the channel was opening')
        cover({on=false})
        waits[#waits]()
        assert(not s.visible and s.target_alpha == 0, 'they stayed over the picture')
        """));

    [Fact]
    public void DigitsOpenTheChannelListWhileAChannelIsOn() => Assert.Equal("passed", Live("""
        for digit = 0, 9 do assert(not keys['silo-live-digit-' .. digit], 'a digit is bound without a channel') end
        local function bound()
            -- mpv is told as the script comes to rest.
            mp.flush_keybindings()
            local n = 0
            for _, binding in ipairs(mp.get_property_native('input-bindings')) do
                if tostring(binding.cmd):find('silo-live-digit-', 1, true) then n = n + 1 end
            end
            return n
        end
        assert(bound() == 0, 'mpv has them without a channel')
        hud({channels=true}) cover({on=false}) live.cover_alpha = 0 shown(1)
        assert(bound() == 10, 'ten digits: ' .. bound())
        sent = {}
        keys['silo-live-digit-5']() keys['silo-live-digit-0']()
        assert(table.concat(sent, '|') == 'silo-live-list 5|silo-live-list 0', table.concat(sent, '|'))
        handlers['osc-live-clear']()
        assert(bound() == 0, 'the title after the channel has them')
        """));

    [Theory]
    [InlineData(1440, 900)]
    [InlineData(620, 480)]
    public void AllControlsFitWithTheChannelList(int width, int height) => Assert.Equal("passed", Live("""
        hud({channels=true, buttons={{id='captions', icon='captions', on=true, enabled=true}}})
        cover({on=false}) live.cover_alpha = 0 shown(1)
        local L = s.layout
        local order = {'btn_exit', 'btn_live_star', 'btn_live_down', 'btn_live_up', 'btn_live_guide', 'btn_live_list'}
        for i = 2, #order do assert(L[order[i]].x >= L[order[i-1]].x + L[order[i-1]].w, order[i] .. ' overlaps') end
        assert(L.btn_live_list.x + L.btn_live_list.w <= s.osd_width, 'the list button leaves the window')
        assert(has(s.osc_overlay.data, 'Channels') == (s.osd_width >= 768), 'its label')
        """, width, height));

    [Fact]
    public void TheControlsGoWhileTheListIsOpenAndTheCoverStandsInThePicturesPart() => Assert.Equal("passed", Live("""
        local function told() local last for _, message in ipairs(sent) do if message:find('^silo%-live%-layout ') then last = message end end return last end
        hud({channels=true}) cover({on=false}) live.cover_alpha = 0 shown(1)
        assert(s.osc_overlay.data ~= '', 'the controls')
        sent = {}
        handlers['osc-live-browsing']('true', '0.4667', '0') shown(1)
        assert(s.osc_overlay.data == '', 'the controls stay beside the list')
        local function key(name) sent = {} keys[name]() return table.concat(sent, '|') end
        assert(key('silo-channel-up') == '' and key('silo-seek-back') == '' and key('silo-menu-home') == '', 'a key of the picture works beside the list')
        assert(key('silo-menu-escape') == 'silo-live-list close', 'Escape closes the list, not the player')
        s.controller_focus_name = nil
        keys['silo-control-focus-next']()
        assert(s.controller_focus_name == nil, 'the focus went to a control that is not there')

        -- A stall, and a cover that comes meanwhile, are in the middle of what the picture has.
        handlers['osc-live-stall'](json.format_json({ring=true, text=''})) shown(1)
        assert(live.stall_overlay.data ~= '', 'the ring')
        handlers['osc-live-stall'](json.format_json({ring=false, text=''}))
        sent = {}
        cover({title='The channel stopped', detail='Something went wrong.', retry='Try again'}) shown(1)
        local c, W = live.column, math.floor(1440 * (1 - 0.4667) + 0.5)
        assert(math.abs(c.tile_x + c.tile / 2 - W / 2) <= 1, 'the tile is not in the middle: ' .. c.tile_x)
        local retry = s.layout.btn_live_retry
        assert(retry and retry.x > 0 and retry.x + retry.w < W, 'Try again is under the list')
        assert(told():find('^silo%-live%-layout ' .. W .. ' 900 '), 'the ground is made for another size: ' .. tostring(told()))
        handlers['osc-live-frame']('picture', 'C:/frame.bgra', '640', '400', '2560', '5', '0') shown()
        assert(bitmaps[22].dw == W + 8 and bitmaps[22].dh == 908, 'the copy of the picture goes under the list')

        -- Under the picture instead of beside it.
        handlers['osc-live-browsing']('true', '0', '0.64') shown(1)
        assert(live.column.tile_y + live.column.tile < 900 * 0.36, 'the cover is under the sheet')

        sent = {}
        handlers['osc-live-browsing']('false') cover({on=false}) live.cover_alpha = 0 shown(1)
        assert(s.osc_overlay.data ~= '' and s.visible, 'the controls do not come back')
        assert(told():find('^silo%-live%-layout 1440 900 '), tostring(told()))
        assert(key('silo-menu-escape') ~= 'silo-live-list close', 'Escape is still the list')
        """));

    [Fact]
    public void TheLibrarysControlsAreAsTheyWereAfterAChannel() => Assert.Equal("passed", Live("""
        s.duration, s.time_pos = 3600, 60
        s.content_title = 'A film'
        shown()
        local before = s.osc_overlay.data
        local play = s.layout.btn_play.cx
        assert(has(before, 'A film') and s.layout.btn_minimize, 'the library HUD')
        s.skip_visible, s.playback_loading = true, true
        hud() cover({busy=true, status='Tuning'}) shown(1)
        assert(not s.skip_visible and not s.playback_loading, 'something of the title stayed over the channel')
        assert(not has(s.osc_overlay.data, 'A film'), 'the title stayed')
        handlers['osc-live-clear']()
        assert(live.cover_overlay.data == '' and s.osc_overlay.data == '' and not live.on, 'the channel is gone')
        shown()
        assert(s.layout.btn_play.cx == play and s.osc_overlay.data == before, 'the library HUD differs')
        assert(press('btn_minimize') == 'silo-minimize', 'Minimize')
        """));
}
