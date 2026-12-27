namespace SiloPlayer.Tests;

/// <summary>A live channel's playback information: the real script in the bundled mpv.</summary>
public sealed partial class MpvOscRuntimeTests
{
    // A session that plays, and the rows the host would say of it.
    private const string LiveInfoSetup = """
        local LONG = 'Passing this stream through failed in the last hour: its video has no clean start points, which some players can’t begin on'
        local function rows(more, generation)
            local sections = {
                {header='PLAYBACK STREAM INFO', rows={{id='live.stream.method', label='Play method', value='Transcode'},
                    {id='live.stream.why.0', label='Why', value=LONG}}},
                {header='PLAYER', rows={{id='live.player.size', label='Player dimensions', value=more or '1440×900'}}},
                {header='FOR SUPPORT', rows={{id='live.support.session', label='Session', value='0190f0a2-7f0a-7c11-9a54-3c1b6f3f9d2e'}}}}
            handlers['osc-live-info'](json.format_json({title='Playback info', sections=sections, locale_generation=generation}))
        end
        local function playing(info)
            hud({info=info or 's1/1'}) cover({on=false}) live.cover_alpha = 0 shown(1)
        end
        local function all() return table.concat(sent, '|') end
        local function open()
            local said = press('btn_live_info')
            assert(has(said, 'silo-live-info true'), 'the host was not told: ' .. said)
            sent = {}
            rows() shown()
        end
        local function drawn() return s.stats_overlay.data or '' end
        local function inside(x, y, r) return x >= r.x and x <= r.x + r.w and y >= r.y and y <= r.y + r.h end
        """;

    private static string LiveInfo(string test, int width = 1440, int height = 900) => Live(LiveInfoSetup + "\n" + test, width, height);

    [Theory]
    [InlineData(1440, 900)]
    [InlineData(1000, 640)]
    [InlineData(620, 900)]
    public void TheButtonStandsUnderTheCardAndThePanelTopLeftAboveTheHead(int width, int height) => Assert.Equal("passed", LiveInfo("""
        -- Without a session to tell about there is no button, and the key does nothing.
        hud() cover({on=false}) live.cover_alpha = 0 shown(1)
        assert(s.layout.btn_live_info == nil, 'a button without a session')
        handlers['osc-toggle-stats']()
        assert(not s.stats_visible, 'the panel opened without a session')
        playing()
        local W, button, card = s.osd_width, s.layout.btn_live_info, s.layout.live_card
        assert(button.y == 80 and button.y >= card.y + card.h and button.x + button.w == W - (W >= 640 and 32 or 16), 'the button is not under the card')
        sent = {}
        handlers['osc-toggle-stats']()
        assert(all():find('silo-live-info true', 1, true), 'the key did not open it')
        -- Nothing is drawn before the rows are here.
        assert(s.stats_panel_rect == nil and drawn() == '', 'an empty panel was drawn')
        sent = {}
        rows() shown()
        local p = s.stats_panel_rect
        assert(p.x == (W >= 640 and 32 or 16) and p.y == 80 and p.w == math.min(352, W - 32), 'the panel is not where the web has it')
        assert(p.y + p.h <= s.layout.live_head.bottom - 64 and p.h > 100, 'the panel runs into the channel head')
        for _, text in ipairs({'Playback info', 'PLAYBACK STREAM INFO', 'Play method', 'Transcode', 'Passing this stream'}) do
            assert(has(drawn(), text), text .. ' is not drawn')
        end
        assert(not has(drawn(), LONG), 'a long sentence was not wrapped')
        assert(has(all(), 'silo-stats-panel-rows open'), 'the rows were not handed over for the screen reader')
        sent = {}
        rows('1000×700') shown()
        assert(has(all(), 'silo-stats-panel-rows update') and has(drawn(), '1000×700'), 'a change was not drawn')
        -- Where the panel scrolls, the arrows reach its last row; the session's id stands whole on a line.
        for _ = 1, 20 do keys['silo-vol-down']() end
        assert(has(drawn(), '0190f0a2-7f0a-7c11-9a54-3c1b6f3f9d2e'), 'the session id is not drawn whole')
        """, width, height));

    [Fact]
    public void ThePanelHoldsTheControlsAndClosesByItsCloseEscapeAndKey() => Assert.Equal("passed", LiveInfo("""
        playing() open()
        handlers['osc-hide']()
        assert(s.visible, 'the controls left an open panel')
        -- A click on it is its own: the picture does not pause.
        local p = s.stats_panel_rect
        sent = {}
        handlers['osc-mouse-down'](p.x + p.w / 2, p.y + p.h / 2)
        handlers['osc-mouse-up'](p.x + p.w / 2, p.y + p.h / 2)
        handlers['osc-video-click'](p.x + p.w / 2, p.y + p.h / 2)
        assert(not has(all(), 'silo-pause-toggle') and s.stats_visible, 'a click went through the panel')
        local close = s.stats_close_rect
        sent = {}
        handlers['osc-mouse-down'](close.x + close.w / 2, close.y + close.h / 2)
        handlers['osc-mouse-up'](close.x + close.w / 2, close.y + close.h / 2)
        assert(has(all(), 'silo-live-info false') and not s.stats_visible and s.stats_panel_rect == nil and drawn() == '', 'Close: ' .. all())
        handlers['osc-hide']()
        assert(not s.visible, 'the controls are still held')

        shown(1) open()
        sent = {}
        keys['silo-menu-escape']()
        assert(has(all(), 'silo-live-info false') and not has(all(), 'silo-escape-unhandled') and drawn() == '', 'Escape: ' .. all())

        shown(1) open()
        sent = {}
        handlers['osc-toggle-stats']()
        assert(has(all(), 'silo-live-info false') and drawn() == '', 'the key: ' .. all())
        -- What was on its way for a panel that closed draws nothing.
        rows() shown()
        assert(drawn() == '', 'a late answer drew the panel again')
        """));

    [Fact]
    public void TheKeyReversesAFadeAndThePanelOwnsPressesBeforeTheNextFrame() => Assert.Equal("passed", LiveInfo("""
        s.idle, s.pause = false, false
        playing()
        for _, elapsed in ipairs({1, 0.28}) do
            handlers['osc-hide']()
            now = now + elapsed
            osc_test_tick()
            assert(not s.visible and s.current_alpha < 0.1 and (s.current_alpha == 0) == (elapsed == 1), 'wrong fade state')
            keys.I()
            assert(s.visible and s.target_alpha == 1, 'I did not restore the HUD')
            rows()
            local p, close = s.stats_panel_rect, s.stats_close_rect
            sent = {}
            handlers['osc-video-click'](p.x + 30, p.y + 50)
            handlers['osc-mouse-down'](close.x + 10, close.y + 10)
            handlers['osc-mouse-up'](close.x + 10, close.y + 10)
            handlers['osc-video-click'](close.x + 10, close.y + 10)
            assert(not s.stats_visible and not has(all(), 'silo-pause-toggle'), 'Close lost its click during fade')
            now = now + 1
            osc_test_tick()
            assert(s.current_alpha == 1 and s.osc_overlay.data ~= '', 'controls stayed hidden')
        end
        """));

    [Fact]
    public void TheFormerPanelDoesNotHoldTheIdleTimer() => Assert.Equal("passed", LiveInfo("""
        s.idle, s.pause = false, false
        playing() open()
        local timers, timeout = {}, mp.add_timeout
        mp.add_timeout = function(delay, fn)
            local timer = timeout(delay, fn)
            timers[timer] = {delay=delay, run=fn}
            return timer
        end
        local p = s.stats_panel_rect
        handlers['osc-mouse-move'](p.x + 40, p.y + 100)
        assert(s.mouse_in_window and s.mouse_in_bar, 'not hovering over the panel')
        keys.I()
        assert(not s.stats_visible and s.hide_timer, 'no idle timer after close')
        for _ = 1, 3 do
            local timer = s.hide_timer and timers[s.hide_timer]
            now = now + (timer and timer.delay or 3)
            if timer then timer.run() end
            osc_test_tick()
        end
        assert(not s.mouse_in_bar and not s.visible and s.current_alpha == 0, 'former panel pinned the controls')
        """));

    [Fact]
    public void LiveMeasurementsStayBoundedAtOneResolution() => Assert.Equal("passed", LiveInfo("""
        playing() open()
        for i = 1, 4096 do live.wrap(tostring(i) .. ' s', 180, 14) end
        rows('4096 s')
        local count = 0
        for _ in pairs(live.widths) do count = count + 1 end
        assert(count > 0 and count <= 1024 and has(drawn(), '4096 s'), 'retained widths: ' .. count)
        """));

    [Fact]
    public void PictureInPictureLeavesTheTimelineAndPlayAccessible() => Assert.Equal("passed", LiveInfo("""
        playing() bar() open()
        local native = mp.get_property_native
        mp.get_property_native = function(name, fallback)
            if name == 'osd-dimensions' then return {w=480, h=270} end
            return native(name, fallback)
        end
        sent = {}
        shown(1)
        assert(not s.stats_visible and not s.stats_panel_rect and has(all(), 'silo-live-info false'), 'resize left the panel over the bar')
        keys.I()
        assert(not s.stats_visible and not s.layout.btn_live_info, 'offered a panel without room')
        local b = s.layout.live_bar
        handlers['osc-mouse-down'](b.x1 + 20, b.y)
        assert(s.dragging_seek, 'timeline was blocked')
        handlers['osc-mouse-up'](b.x1 + 20, b.y)
        assert(has(press('btn_play'), 'silo-pause-toggle'), 'Play was blocked')
        """));

    [Fact]
    public void AnotherSessionNoneAndTheChannelListTakeThePanelAway() => Assert.Equal("passed", LiveInfo("""
        playing() open()
        -- The same session, said again: it stays.
        sent = {}
        hud({info='s1/1', left='11m left'}) shown()
        assert(s.stats_visible and drawn() ~= '' and not has(all(), 'silo-live-info'), 'a heartbeat closed it')
        hud({info='s2/1'}) shown()
        assert(has(all(), 'silo-live-info false') and drawn() == '', 'another session kept the panel')
        open()
        sent = {}
        hud({info=''}) shown()
        assert(has(all(), 'silo-live-info false') and drawn() == '' and s.layout.btn_live_info == nil, 'no session: ' .. all())

        playing() open()
        sent = {}
        handlers['osc-live-browsing']('true', '0.4', '0') shown()
        assert(drawn() == '' and s.stats_panel_rect == nil and s.layout.btn_live_info == nil, 'the list has the room')
        assert(not has(all(), 'silo-stats-panel-rows'), 'hidden rows were announced or closed')
        handlers['osc-live-browsing']('false') shown()
        assert(drawn() ~= '' and s.stats_panel_rect and not has(all(), 'silo-live-info'), 'the panel did not come back')
        assert(has(all(), 'silo-stats-panel-rows update'), 'unchanged rows were not handed back on return')
        sent = {}
        handlers['osc-live-browsing']('true', '0.4', '0') shown()
        rows('1000×700') shown()
        assert(not has(all(), 'silo-stats-panel-rows'), 'new rows were announced while browsing')
        handlers['osc-live-browsing']('false') shown()
        assert(has(all(), 'silo-stats-panel-rows update') and has(all(), '1000×700'), 'the latest rows did not return')
        sent = {}
        handlers['osc-live-clear']()
        assert(has(all(), 'silo-live-info false') and not s.stats_visible and drawn() == '', 'leaving: ' .. all())
        """));

    [Fact]
    public void CachedRowsKeepTheirLocaleUntilTheNextReading() => Assert.Equal("passed", LiveInfo("""
        playing() open() rows(nil, 7)
        handlers['osc-live-browsing']('true', '0', '0')
        sent = {}
        handlers['osc-live-browsing']('false') shown()
        assert(json.parse_json(s.stats_rows_sent)[1].locale_generation == 7, 'cached rows lost their generation')
        sent = {}
        rows(nil, 8)
        assert(has(all(), 'silo-stats-panel-rows update') and json.parse_json(s.stats_rows_sent)[1].locale_generation == 8,
            'a fresh locale with unchanged values was not handed back')
        """));

    [Fact]
    public void TheButtonIsOnTheCoverAndAnOpenPanelHasItsOwnGround() => Assert.Equal("passed", LiveInfo("""
        -- What the host was last told to keep clear of the cover.
        local told
        local function layouts()
            for _, message in ipairs(sent) do if message:find('silo-live-layout ', 1, true) == 1 then told = message end end
            return told or ''
        end
        local function hole(r) return string.format('%.1f %.1f %.1f %.1f', r.x, r.y, r.w, r.h) end
        sent = {}
        hud({info='s1/1'}) cover({status='Loading the picture'}) shown(1)
        local button = assert(s.layout.btn_live_info, 'no button on the cover')
        -- An icon with no ground of its own, as the web's: the picture's copy lies over it as over the words.
        assert(not has(layouts(), hole(button)), 'the button was given a black disc')
        assert(has(press('btn_live_info'), 'silo-live-info true'), 'the button is dead on the cover')
        sent = {}
        rows() shown() shown()
        local panel = hole(s.stats_panel_rect)
        assert(has(layouts(), panel), 'the panel is under the cover: ' .. layouts())
        cover({on=false}) live.cover_alpha = 0 shown(1)
        assert(not has(layouts(), panel) and drawn() ~= '', 'the panel still has its hole with no cover')
        cover({status='Loading the picture'}) shown()
        assert(has(layouts(), panel), 'the hole did not come back')
        handlers['osc-toggle-stats']() shown()
        assert(not has(layouts(), panel), 'a closed panel kept its hole')
        """));

    [Theory]
    [InlineData(1000, 480)]
    [InlineData(620, 480)]
    public void OnALowWindowThePanelStandsBesideTheHead(int width, int height) => Assert.Equal("passed", LiveInfo("""
        playing() open()
        local W, H, p = s.osd_width, s.osd_height, s.stats_panel_rect
        assert(p.x + p.w == W - 80 and p.w == math.floor(W * 0.5 - 80) and p.y == 80, 'not beside the channel: ' .. p.x .. ' ' .. p.w)
        assert(p.h <= H - 224 and p.y + p.h <= H, 'too tall: ' .. p.h)
        assert(p.x >= math.floor(W * 0.48) - 1 or W < 800, 'over the channel lines')
        """, width, height));
}
