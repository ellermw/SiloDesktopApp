namespace SiloPlayer.Tests;

/// <summary>A scheduled channel's program in the library's own HUD: the real script in the bundled mpv.</summary>
public sealed partial class MpvOscRuntimeTests
{
    // A film an hour in, on a channel that is a little further.
    private const string ProgramSetup = """
        local function program(more)
            local data = {on=true, at_live=true, edge=3700}
            for key, value in pairs(more or {}) do data[key] = value end
            handlers['osc-live-program'](json.format_json(data))
        end
        local function on_air()
            hud() cover({busy=true, status='Loading the picture'}) shown(1)
            s.duration, s.time_pos, s.idle = 7200, 3600, false
            s.content_title, s.content_subtitle = 'The Lighthouse', 'A subtitle of the library'
            s.audio_tracks = {{index=0, language='en', channels=2}, {index=1, language='de', channels=6}}
            s.chapters = {{index=0, title='Opening', start_seconds=0, end_seconds=2000}, {index=1, title='Middle', start_seconds=2000, end_seconds=7200}}
            program() cover({on=false}) shown(1)
        end
        """;

    private static string Scheduled(string test, int width = 1440, int height = 900) => Live(ProgramSetup + "\n" + test, width, height);

    [Theory]
    [InlineData(3840, 2160)]
    [InlineData(1440, 900)]
    [InlineData(1000, 640)]
    [InlineData(620, 480)]
    public void AProgramHasTheLibrarysControlsWithTheChannelsAroundThem(int width, int height) => Assert.Equal("passed", Scheduled("""
        hud() cover({busy=true}) shown(1)
        local exit, card = s.layout.btn_exit, s.layout.live_card
        on_air()
        local L = s.layout
        assert(L.btn_exit.x == exit.x and L.btn_exit.w == exit.w and L.live_card.x == card.x and L.live_card.y == card.y, 'the top moved as the picture came')
        assert(L.btn_minimize.x < -100, 'a channel has no minimized player')
        assert(L.btn_quality ~= nil or L.btn_more ~= nil, 'the library rail is there')
        for _, name in ipairs({'btn_play', 'btn_skip_back', 'btn_skip_fwd', 'btn_cc', 'btn_more', 'btn_fullscreen', 'btn_live'}) do
            local r = assert(L[name], name .. ' is missing')
            assert(r.x >= 0 and r.y >= 0 and r.x + r.w <= s.osd_width + 1 and r.y + r.h <= s.osd_height + 1, name .. ' leaves the window')
        end
        assert(L.seek_bar.x2 < L.btn_live.x and math.abs(L.btn_live.cy - L.seek_bar.draw_y) <= 1, 'the way to live is not beside the bar')
        assert(L.live_head.bottom < L.seek_bar.draw_y and L.btn_play.y > 60 * (s.osd_width > 1920 and 1.4 or 1), 'the head is not over the bar')
        local ass = s.osc_overlay.data
        for _, text in ipairs({'Harbour One', 'The Lighthouse (2024)', 'Up next', 'LIVE', '1:00:00'}) do assert(has(ass, text), text .. ' is not drawn') end
        -- The end of the file is told in the channel's zone, by its name.
        local now_at = os.time
        os.time = function(at) return at and now_at(at) or 1767340800 end
        program({zone_seconds=3600, zone='CET'}) shown()
        os.time = now_at
        assert(has(s.osc_overlay.data, '10:00 AM CET') or has(s.osc_overlay.data, '10:00 am CET'), 'the end of the file in another zone')
        assert(not has(ass, 'A subtitle of the library') and not has(ass, 'Middle'), 'the library title is there too')
        """, width, height));

    [Fact]
    public void TheHudOfAProgramAnswersForBoth() => Assert.Equal("passed", Scheduled("""
        on_air()
        for name, message in pairs({btn_live_star='silo-live-favorite', btn_live_up='silo-live-channel up', btn_live_guide='silo-live-guide',
            btn_play='silo-pause-toggle', btn_fullscreen='silo-fullscreen-toggle', btn_exit='silo-exit'}) do
            local got = press(name)
            assert(got == message, name .. ' said ' .. got)
        end
        assert(press('btn_live_down') == '' and press('btn_live') == '', 'a dimmed control answered')
        assert(press('btn_skip_back'):find('silo%-seek%-relative %-'), 'the library skip')
        program({at_live=false}) shown()
        assert(has(s.osc_overlay.data, 'GO TO LIVE'), 'behind live')
        assert(press('btn_live') == 'silo-live-golive', 'the way back to live')
        local function key(name) sent = {} keys[name]() return table.concat(sent, '|') end
        assert(key('silo-channel-up') == 'silo-live-channel up false' and key('silo-go-live') == 'silo-live-golive' and key('silo-menu-end') == 'silo-live-golive', 'the channel keys')
        -- The host was told that the controls are up, and hears when they go.
        sent = {} s.current_alpha, s.target_alpha, s.visible = 0, 0, false now = now + 1 osc_test_tick()
        assert(has(table.concat(sent, '|'), 'silo-live-controls false'), 'the host still thinks that the controls are seen')
        """));

    [Fact]
    public void AProgramReturnsItsStatsAfterBrowsingEvenWithoutAnotherSample() => Assert.Equal("passed", Scheduled("""
        on_air()
        handlers['osc-toggle-stats']()
        assert(s.stats_panel_rect and s.stats_rows_sent, 'no program stats')
        sent = {}
        handlers['osc-live-browsing']('true', '0', '0')
        handlers['osc-live-browsing']('true', '0.4', '0') shown(1)
        assert(not s.stats_panel_rect and not has(table.concat(sent, '|'), 'silo-stats-panel-rows'), 'hidden program stats were sent')
        handlers['osc-live-browsing']('false')
        assert(s.stats_panel_rect and has(table.concat(sent, '|'), 'silo-stats-panel-rows update'), 'the program did not return its rows')
        """));

    [Fact]
    public void ClosingTheListReturnsFocusToChannelsOnLiveAndScheduledChannels() => Assert.Equal("passed", Scheduled("""
        local function check()
            hud({channels=true}) cover({on=false}) shown(1)
            s.controller_focus_name = 'btn_live_list'
            sent = {} keys['silo-menu-activate']()
            assert(sent[1] == 'silo-live-list', 'Enter did not open the list')
            handlers['osc-live-browsing']('true', '0.4', '0') shown(1)
            assert(not s.controller_focus_name, 'the hidden button kept focus')
            handlers['osc-live-browsing']('true', '0.5', '0')
            sent = {} keys['silo-menu-escape']()
            assert(sent[1] == 'silo-live-list close', 'Escape did not close the list')
            handlers['osc-live-browsing']('false') shown(1)
            assert(s.controller_focus_name == 'btn_live_list', 'Channels did not regain focus')
            sent = {} keys['silo-menu-activate']()
            assert(sent[1] == 'silo-live-list', 'Enter did not reopen the list')
        end
        check()
        on_air()
        check()
        """));

    [Fact]
    public void ClosingTheListSkipsUnavailableControlsAndOtherChannels() => Assert.Equal("passed", Live("""
        hud({channels=true, channel_sequence=1}) shown(1)
        s.controller_focus_name = 'btn_live_up'
        handlers['osc-live-browsing']('true')
        hud({channels=true, channel_sequence=1, up=false})
        handlers['osc-live-browsing']('false')
        assert(not s.controller_focus_name, 'a disabled button regained focus')
        s.controller_focus_name = 'btn_live_list'
        handlers['osc-live-browsing']('true')
        hud({channels=true, channel_sequence=2})
        handlers['osc-live-browsing']('false')
        assert(not s.controller_focus_name, 'focus followed the list to another channel')
        """));

    [Fact]
    public void TheChannelListKeepsTheHudHiddenAcrossTheFirstPicture() => Assert.Equal("passed", Scheduled("""
        hud({channels=true}) cover({busy=true}) shown(1)
        handlers['osc-live-tile']('head', 'C:/head.bgra', '48', '5', '0')
        handlers['osc-live-browsing']('true', '0.4', '0') shown(1)
        s.duration, s.time_pos, s.idle = 7200, 3600, false
        program() cover({on=false}) shown(0.15)
        assert(live.cover_alpha > 0 and s.osc_overlay.data == '', 'the card returned during the fade')
        handlers['osc-mouse-move'](600, 400, 'true') shown(1)
        assert(live.cover_alpha == 0 and s.osc_overlay.data == '' and not bitmaps[20], 'the program HUD appeared beside the list')
        for _, name in ipairs({'btn_live_list', 'btn_play'}) do
            local r = s.layout[name]
            assert(not s.hit_hud(r.x + r.w / 2, r.y + r.h / 2) and press(name) == '', name .. ' answered while hidden')
        end
        keys['silo-control-focus-next']()
        assert(not s.controller_focus_name, 'a hidden control took focus')
        sent = {} keys['silo-menu-escape']()
        assert(table.concat(sent, '|') == 'silo-live-list close', 'Escape did not close just the list')
        handlers['osc-live-browsing']('false') shown(1)
        assert(bitmaps[20] and has(s.osc_overlay.data, 'Channels') and press('btn_live_list') == 'silo-live-list', 'the controls did not return')
        sent = {} keys['silo-live-digit-6']()
        assert(sent[1] == 'silo-live-list 6', 'the program lost the digit binding')
        s.controller_focus_name = 'btn_play'
        handlers['osc-live-browsing']('true', '0.4', '0') shown(1)
        assert(not s.controller_focus_name and has(table.concat(sent, '|'), 'silo-live-controls false'), 'the hidden controls kept focus or were reported visible')
        assert(s.osc_overlay.data == '' and not bitmaps[20], 'the list left the program HUD or its logo behind')
        """));

    [Fact]
    public void TheBarEndsWhereTheChannelIs() => Assert.Equal("passed", Scheduled("""
        on_air()
        local bar = s.layout.seek_bar
        local function at(seconds) return bar.x1 + (bar.x2 - bar.x1) * seconds / 7200 end
        sent = {}
        handlers['osc-mouse-down'](at(6000), bar.draw_y)
        shown()
        assert(math.abs(s.seek_drag_pos * 7200 - 3700) < 1, 'the thumb ran ahead of the channel: ' .. s.seek_drag_pos * 7200)
        handlers['osc-mouse-up'](at(6000), bar.draw_y)
        local target = table.concat(sent, '|'):match('silo%-seek%-absolute ([%d%.]+)')
        assert(target and math.abs(tonumber(target) - 3700) < 1, 'the seek went to ' .. tostring(target))
        now = now + 1 sent = {}
        handlers['osc-mouse-down'](at(1800), bar.draw_y)
        handlers['osc-mouse-up'](at(1800), bar.draw_y)
        target = table.concat(sent, '|'):match('silo%-seek%-absolute ([%d%.]+)')
        assert(target and math.abs(tonumber(target) - 1800) < 20, 'back in the program: ' .. tostring(target))
        """));

    [Fact]
    public void TheCoverFadesIntoAProgramAndComesBackAtOnce() => Assert.Equal("passed", Scheduled("""
        hud() cover({busy=true, status='Loading the picture'}) shown(1)
        s.duration, s.time_pos = 7200, 3600
        program() cover({on=false})
        shown(0.15)
        assert(live.cover_alpha > 0.4 and live.cover_alpha < 0.6 and live.cover_overlay.data ~= '', 'the cover fades: ' .. live.cover_alpha)
        shown(0.2)
        assert(live.cover_overlay.data == '', 'the cover is still there')
        s.stats_visible = true
        cover({busy=true, status='Tuning'})
        assert(live.on and not live.program and has(live.cover_overlay.data, 'Tuning'), 'the cover is not there at once')
        assert(not s.stats_visible and s.layout.seek_bar == nil, 'the library controls are still there')
        program({on=false}) shown()
        assert(live.on, 'the host said it twice')
        -- Another player's wait shows nothing over the cover.
        handlers['osc-set-transport-reloading']('true')
        assert(not s.playback_wait_overlay or s.playback_wait_overlay.data == '', 'a spinner over the cover')
        handlers['osc-live-clear']()
        assert(not live.on and not live.program, 'the channel is still there')
        """));

    [Fact]
    public void AfterAChannelTheLibrarysHudIsAsItWas() => Assert.Equal("passed", Scheduled("""
        on_air()
        handlers['osc-live-clear']()
        shown(1)
        local L = s.layout
        assert(L.btn_minimize.x > 0 and L.btn_live == nil and L.live_card == nil and L.live_head == nil, 'something of the channel stayed')
        assert(has(s.osc_overlay.data, 'The Lighthouse') and has(s.osc_overlay.data, 'Middle'), 'the title')
        """));
}
