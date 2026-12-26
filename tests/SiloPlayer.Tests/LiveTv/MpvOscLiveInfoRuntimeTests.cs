namespace SiloPlayer.Tests;

/// <summary>A live channel's playback information: the real script in the bundled mpv.</summary>
public sealed partial class MpvOscRuntimeTests
{
    // A session that plays, and the rows the host would say of it.
    private const string LiveInfoSetup = """
        local LONG = 'Passing this stream through failed in the last hour: its video has no clean start points, which some players can’t begin on'
        local function rows(more)
            local sections = {
                {header='PLAYBACK STREAM INFO', rows={{id='live.stream.method', label='Play method', value='Transcode'},
                    {id='live.stream.why.0', label='Why', value=LONG}}},
                {header='PLAYER', rows={{id='live.player.size', label='Player dimensions', value=more or '1440×900'}}},
                {header='FOR SUPPORT', rows={{id='live.support.session', label='Session', value='0190f0a2-7f0a-7c11-9a54-3c1b6f3f9d2e'}}}}
            handlers['osc-live-info'](json.format_json({title='Playback info', sections=sections}))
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
        handlers['osc-live-browsing']('false') shown()
        assert(drawn() ~= '' and s.stats_panel_rect and not has(all(), 'silo-live-info'), 'the panel did not come back')
        sent = {}
        handlers['osc-live-clear']()
        assert(has(all(), 'silo-live-info false') and not s.stats_visible and drawn() == '', 'leaving: ' .. all())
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
