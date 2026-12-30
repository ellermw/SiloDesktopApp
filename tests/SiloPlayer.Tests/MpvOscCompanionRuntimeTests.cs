namespace SiloPlayer.Tests;

// Production silo-osc.lua executed in the bundled libmpv: the Watch Companion's button, start chip and way back
// (official #6930, #6941: CompanionButton, StartChip, BackChip, player-hud.css data-companion-crowded).
public sealed partial class MpvOscRuntimeTests
{
    private const string CompanionProbe = AutoplayHudProbe + "\n" + """
        bindings = {}
        local bind = mp.add_forced_key_binding
        mp.add_forced_key_binding = function(key, name, fn, flags) bindings[key] = fn; return bind(key, name, fn, flags) end
        function companion_start(s, json)
            s.idle, s.osc_disabled, s.visible, s.current_alpha, s.target_alpha = false, false, true, 1, 1
            s.duration, s.time_pos, s.audio_tracks = 3600, 30, {{index = 0}}
            handlers['osc-set-companion'](json)
            osc_test_tick()
            sent = {}
        end
        -- The desktop host's own order for one clean click.
        function companion_click(s, rect)
            local x, y = tostring(rect.x + rect.w / 2), tostring(rect.y + rect.h / 2)
            handlers['osc-mouse-down'](x, y)
            handlers['osc-mouse-up'](x, y)
            handlers['osc-video-click'](x, y)
        end
        function companion_sent()
            local result = {}
            for _, value in ipairs(sent) do
                if value:find('silo-companion', 1, true) and not value:find('metrics', 1, true) or value:find('silo-pause', 1, true) then table.insert(result, value) end
            end
            sent = {}
            return table.concat(result, ',')
        end
        companion_chip = '{"button":true,"open":false,"scale":1,"back":"Back to S1 - E3 - 12:34","chip":{"full":{"before":"Previously on ","sub":"- S2 - E3-E5"},"compact":{"before":"Previously on ","sub":"- E3-E5"}}}'
        """;

    private static string RunCompanion(string setup, int width = 1920, int height = 1080) => CaptureStats(1920, 1080, 1920, 1080, false,
        setup: setup, rawAss: true, resultProperty: "user-data/companion", beforeScript: CompanionProbe, windowWidth: width, windowHeight: height);

    [Fact]
    public void CompanionButtonFollowsChaptersOnAFullRailAndSubtitlesOnACompactOne()
    {
        const string setup = """
            local s, L = osc_test_state, osc_test_state.layout
            s.chapters = {{index = 0, title = 'One', start_seconds = 0, end_seconds = 60}}
            companion_start(s, 'null')
            assert(not L.btn_companion, 'A player without the companion drew its button')
            local more = L.btn_more.x
            companion_start(s, '{"button":true,"open":false,"scale":1}')
            local b = L.btn_companion
            assert(b.w == 44 and b.h == 44 and L.btn_more.x == more, 'The settings group moved')
            local place
            if L.compact then
                place = L.btn_cc.x + L.btn_cc.w < b.x and b.x + b.w < L.btn_more.x and not L.btn_chapters
            else
                place = L.btn_chapters.x + L.btn_chapters.w < b.x and b.x + b.w < L.rail_dividers[2] and L.rail_dividers[2] < L.btn_more.x
            end
            handlers['osc-set-companion']('null')
            osc_test_tick()
            mp.set_property('user-data/companion', tostring(place) .. ':' .. tostring(L.btn_companion == nil))
            """;
        Assert.Equal("true:true", RunCompanion(setup));
        Assert.Equal("true:true", RunCompanion(setup, 1000, 700));
    }

    // Without the button the transport leaves the bottom row below 768 px, with it below 896 px.
    [Theory]
    [InlineData(1000, "row:row")]
    [InlineData(880, "row:floating")]
    [InlineData(760, "floating:floating")]
    public void CompanionButtonMovesTheTransportOverThePictureSooner(int width, string expected)
    {
        Assert.Equal(expected, RunCompanion("""
            local s, L = osc_test_state, osc_test_state.layout
            companion_start(s, 'null')
            local before = L.floating_transport and 'floating' or 'row'
            companion_start(s, '{"button":true,"open":false,"scale":1}')
            mp.set_property('user-data/companion', before .. ':' .. (L.floating_transport and 'floating' or 'row'))
            """, width, 700));
    }

    [Fact]
    public void CompanionPressesReachTheHostAndNeverPauseTheVideo()
    {
        Assert.Equal("silo-companion-toggle|false;silo-companion-chip|false;silo-companion-back|false;silo-companion-back-dismiss|false;silo-pause-toggle", RunCompanion("""
            local s, L, clock, out = osc_test_state, osc_test_state.layout, 100, {}
            mp.get_time = function() return clock end
            companion_start(s, companion_chip)
            for _, name in ipairs({'btn_companion', 'btn_chip', 'btn_back', 'btn_back_x'}) do
                clock = clock + 5
                companion_click(s, L[name])
                table.insert(out, companion_sent())
            end
            clock = clock + 5
            companion_click(s, {x = 900, y = 500, w = 2, h = 2})
            table.insert(out, companion_sent())
            mp.set_property('user-data/companion', table.concat(out, ';'))
            """));
    }

    [Fact]
    public void CompanionPartsAreReachedAndPressedFromTheKeyboard()
    {
        Assert.Equal("btn_chip,btn_back,btn_back_x,btn_skip_back,btn_play,btn_skip_fwd,btn_volume,volume_slider,btn_cc,btn_companion,btn_more,btn_fullscreen|"
            + "silo-companion-chip|true,silo-companion-back|true,silo-companion-back-dismiss|true,silo-companion-toggle|true|silo-companion-close|true:none|btn_companion", RunCompanion("""
            local s = osc_test_state
            companion_start(s, companion_chip)
            s.controller_focus_name = 'btn_fullscreen'
            local order = {}
            for _ = 1, 12 do handlers['osc-controller-nav']('right'); table.insert(order, s.controller_focus_name) end
            for _, name in ipairs({'btn_chip', 'btn_back', 'btn_back_x', 'btn_companion'}) do
                s.controller_focus_name = name
                handlers['osc-controller-activate']()
            end
            local pressed = companion_sent()
            -- Back closes the panel before it leaves the player.
            handlers['osc-set-companion']('{"button":true,"open":true,"scale":1}')
            bindings['ESC']()
            local escaped = companion_sent()
            handlers['osc-set-companion']('{"button":true,"open":false,"scale":1}')
            sent = {}
            bindings['ESC']()
            escaped = escaped .. ':' .. (companion_sent() == '' and #sent_matching('silo-companion') == 0 and 'none' or 'sent')
            s.controller_focus_name = nil
            handlers['osc-companion-focus']()
            mp.set_property('user-data/companion', table.concat(order, ',') .. '|' .. pressed .. '|' .. escaped .. '|' .. tostring(s.controller_focus_name))
            """));
    }

    [Fact]
    public void StartChipOutlivesTheControlsAndWaitsForASkipPill()
    {
        Assert.Equal("shown:shown:hidden:shown:hidden", RunCompanion("""
            local s, out = osc_test_state, {}
            local function chip()
                osc_test_tick()
                local data = s.companion_chip_overlay and s.companion_chip_overlay.data or ''
                table.insert(out, data:find('Previously on', 1, true) and data:find('- S2 - E3-E5', 1, true) and 'shown' or 'hidden')
            end
            companion_start(s, companion_chip)
            chip()
            s.current_alpha, s.target_alpha = 0, 0
            chip()
            s.intro_start, s.intro_end, s.intro_mode, s.time_pos = 20, 60, 'ask', 30
            chip()
            s.time_pos = 90
            chip()
            handlers['osc-set-visibility']('false')
            table.insert(out, s.companion_chip_overlay.data == '' and 'hidden' or 'shown')
            mp.set_property('user-data/companion', table.concat(out, ':'))
            """));
    }

    // Below 640 px the way back has its own row under Exit and takes the place of the start chip.
    [Fact]
    public void NarrowPlayerShowsTheShortChipOrTheWayBack()
    {
        Assert.Equal("16,64,short|16,68,none", RunCompanion("""
            local s, L = osc_test_state, osc_test_state.layout
            companion_start(s, companion_chip:gsub('"back":"[^"]*",', ''))
            local data = s.companion_chip_overlay.data
            local first = string.format('%d,%d,%s', L.btn_chip.x, L.btn_chip.y, data:find('E3-E5', 1, true) and not data:find('S2', 1, true) and 'short' or 'long')
            companion_start(s, companion_chip)
            local second = string.format('%d,%d,%s', L.btn_back.x, L.btn_back.y, L.btn_chip and 'chip' or 'none')
            assert(L.btn_back_x.x + L.btn_back_x.w <= s.osd_width - 16, 'The way back runs off the player')
            mp.set_property('user-data/companion', first .. '|' .. second)
            """, 600, 800));
    }

    [Fact]
    public void OpenPanelTakesThePartyCardsCornerAndMovesTheTransportAside()
    {
        Assert.Equal("true:false:false|true:true:true", RunCompanion("""
            local s, L = osc_test_state, osc_test_state.layout
            s.watch_party = {visible = true, is_host = true, code = 'ABCD', member_count = 2, connection_state = 'connected'}
            handlers['osc-native-party-scope'](('1'):rep(32))
            companion_start(s, '{"button":true,"open":false,"scale":1}')
            local function card() return tostring(s.osc_overlay.data:find('ABCD', 1, true) ~= nil) end
            local closed, party, play = card(), L.btn_party, L.btn_play.cx
            companion_start(s, '{"button":true,"open":true,"scale":1}')
            local row = closed .. ':' .. card() .. ':' .. tostring(L.btn_party ~= nil)
            companion_click(s, party)
            local missed = #sent_matching('silo-native-party-open') == 0
            local clear = L.btn_skip_fwd.x + L.btn_skip_fwd.w <= s.osd_width - 384
            mp.set_property('user-data/companion', row .. '|' .. tostring(missed) .. ':' .. tostring(clear) .. ':' .. tostring(L.btn_play.cx < play))
            """, 860, 700));
    }

    // The panel is a window above the picture and would cover the pill: it stands beside the panel, or above it where the panel is a sheet.
    [Theory]
    [InlineData(1920, 1080, 1, "24:same|396:same")]
    [InlineData(1920, 1080, 1.5, "24:same|594:same")]
    [InlineData(860, 480, 1, "24:same|396:same")]
    [InlineData(600, 480, 1, "24:same|342:same")]
    [InlineData(600, 900, 1, "24:same|24:478")]
    public void TheSkipPillStandsClearOfTheOpenPanel(int width, int height, double scale, string expected)
    {
        Assert.Equal(expected, RunCompanion($$"""
            local s = osc_test_state
            local function pill(open)
                companion_start(s, '{"button":true,"open":' .. open .. ',"scale":{{scale.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}')
                s.intro_start, s.intro_end, s.intro_mode, s.time_pos = 20, 60, 'ask', 30
                osc_test_tick()
                return s.skip_rect
            end
            local closed = pill('false')
            local y = closed.y
            local first = (s.osd_width - closed.x - closed.w) .. ':same'
            local r = pill('true')
            mp.set_property('user-data/companion', first .. '|' .. (s.osd_width - r.x - r.w) .. ':' .. (r.y == y and 'same' or tostring(s.osd_height - r.y - r.h)))
            """, width, height));
    }

    [Fact]
    public void ShortLandscapeSkipPillClearsTheDrawerSeekBarAndFloatingTransport()
    {
        Assert.Equal("clear", RunCompanion("""
            local s, L = osc_test_state, osc_test_state.layout
            s.series_context, s.prev_ep_available, s.next_ep_available = true, true, true
            companion_start(s, '{"button":true,"open":true,"scale":1}')
            s.intro_start, s.intro_end, s.intro_mode, s.time_pos = 20, 60, 'ask', 30
            osc_test_tick()
            local p = s.skip_rect
            assert(L.floating_transport and p.x >= 0 and p.y >= 0 and p.x + p.w <= 700 - 384 and p.y + p.h <= L.seek_bar.y)
            for _, name in ipairs({'btn_prev_ep', 'btn_skip_back', 'btn_play', 'btn_skip_fwd', 'btn_next_ep'}) do
                local r = L[name]
                assert(p.x + p.w <= r.x or r.x + r.w <= p.x or p.y + p.h <= r.y or r.y + r.h <= p.y, name)
            end
            mp.set_property('user-data/companion', 'clear')
            """, 700, 330));
    }

    // A viewer who asked for a line inside an intro or a recap hears it: neither is skipped on its own, once.
    [Theory]
    [InlineData("'48213','25',''", "0:0:true")]
    [InlineData("'48213','','25'", "0:0:true")]
    [InlineData("'48213','75',''", "1:1:true")]
    [InlineData("'999','25',''", "1:1:true")]
    public void AutomaticSkipLeavesTheAskedLineAlone(string hold, string expected)
    {
        Assert.Equal(expected, RunCompanion($$"""
            local s, clock = osc_test_state, 100
            mp.get_time = function() return clock end
            companion_start(s, 'null')
            local function skips(kind)
                handlers['osc-set-markers']('{"content_id":"' .. kind .. '","file_id":48213,"load_generation":1,"play_generation":1,"' .. kind .. '_start":20,"' .. kind .. '_end":60}')
                handlers['osc-hold-marker-line']({{hold}})
                s.intro_mode, s.auto_skip_recap, s.time_pos, sent = 'always', true, 24, {}
                osc_test_check()
                clock = clock + 1
                osc_test_check()
                return #sent_matching('silo-seek-absolute')
            end
            local intro = skips('intro')
            local recap = skips('recap')
            -- The manual skip of a recap still shows.
            mp.set_property('user-data/companion', intro .. ':' .. recap .. ':' .. tostring(s.skip_visible == true or recap == 1))
            """));
    }

    [Theory]
    [InlineData("intro", 24)]
    [InlineData("recap", 25)]
    public void SelectedDialogueHoldsTheMarkerUntilAnOrdinarySeek(string kind, int target)
    {
        Assert.Equal("0:true:false", RunCompanion($$"""
            local s = osc_test_state
            companion_start(s, 'null')
            s.time_pos = 65
            handlers['osc-set-markers']('{"content_id":"episode","file_id":48213,"load_generation":1,"play_generation":1,"{{kind}}_start":20,"{{kind}}_end":60}')
            s.intro_mode, s.auto_skip_recap, sent = 'always', true, {}
            handlers['osc-hold-marker-line']('48213', '', '25')
            s.time_pos = {{target}}
            osc_test_check()
            local held = s.holds_asked_line(20, 60)
            handlers['osc-hold-marker-line']('48213', '', '')
            mp.set_property('user-data/companion', #sent_matching('silo-seek-absolute') .. ':' .. tostring(held) .. ':' .. tostring(s.holds_asked_line(20, 60)))
            """));
    }

    [Fact]
    public void CompanionToldWhereTheControlsEndOncePerLayout()
    {
        Assert.Equal("silo-companion-metrics|148|68|1920|1080|row", RunCompanion("""
            local s = osc_test_state
            sent = {}
            s.idle, s.osc_disabled, s.visible, s.current_alpha, s.target_alpha = false, false, true, 1, 1
            handlers['osc-set-companion']('{"button":true,"open":false,"scale":1}')
            for _ = 1, 5 do osc_test_tick() end
            handlers['osc-set-companion']('{"button":true,"open":true,"scale":1}')
            for _ = 1, 5 do osc_test_tick() end
            mp.set_property('user-data/companion', table.concat(sent_matching('silo-companion-metrics'), ','))
            """));
    }
}
