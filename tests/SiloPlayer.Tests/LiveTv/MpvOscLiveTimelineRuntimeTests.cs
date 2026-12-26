namespace SiloPlayer.Tests;

/// <summary>The timeline of a live channel in the real script: what it shows, and what a press on it asks for.</summary>
public sealed partial class MpvOscRuntimeTests
{
    // On a channel with a picture, and the pointer on the bar at a share of its length.
    private const string TimelineSetup = """
        hud() cover({on=false}) live.cover_alpha = 0
        local function at(share) local b = s.layout.live_bar return b.x1 + (b.x2 - b.x1) * share end
        local function point(share, dy) handlers['osc-mouse-move'](at(share), s.layout.live_bar.y + (dy or 0), 'true') end
        local function down(share) sent = {} handlers['osc-mouse-down'](at(share), s.layout.live_bar.y) end
        local function up(share, dy)
            handlers['osc-mouse-up'](at(share), s.layout.live_bar.y + (dy or 0))
            handlers['osc-video-click'](at(share), s.layout.live_bar.y + (dy or 0))
            return table.concat(sent, '|')
        end
        local function near(a, b) return math.abs(a - b) < 1.5 end
        """;

    private static string Timeline(string test, int width = 1440, int height = 900) => Live(TimelineSetup + "\n" + test, width, height);

    [Fact]
    public void TheThumbIsAtTheEndAtLiveAndWhereTheViewerIsBehindIt() => Assert.Equal("passed", Timeline("""
        bar() shown(1)
        assert(live.thumb_x == s.layout.live_bar.x2, 'at live the thumb is at the end')
        assert(not has(s.osc_overlay.data, '−') and has(s.osc_overlay.data, 'LIVE') and not has(s.osc_overlay.data, 'GO TO LIVE'), 'at live nothing is said of a distance')
        bar({at_live=false, forward=true, behind=92, clock='−1:32', available=294, span=294}) shown()
        assert(near(live.thumb_x, at(1 - 92 / 294)), 'the thumb is not where the viewer is')
        assert(has(s.osc_overlay.data, '−1:32') and has(s.osc_overlay.data, 'GO TO LIVE'), 'the distance and the way back')
        """));

    [Theory]
    [InlineData(1440, 900)]
    [InlineData(620, 480)]
    public void TheBarIsOneLengthWhateverIsSaidBesideIt(int width, int height) => Assert.Equal("passed", Timeline("""
        bar() shown(1)
        local x1, x2, pill = s.layout.live_bar.x1, s.layout.live_bar.x2, s.layout.btn_live.x
        assert((s.layout.live_behind ~= nil) == (s.osd_width >= 640), 'the distance has its room, but on a narrow window')
        for _, view in ipairs({{at_live=false, behind=3594, clock='−59:54', span=3594}, {available=12}, {at_live=false, back=false, forward=true}}) do
            bar(view) shown()
            assert(s.layout.live_bar.x1 == x1 and s.layout.live_bar.x2 == x2 and s.layout.btn_live.x == pill, 'the bar changed its length')
        end
        assert(s.layout.btn_live_back.x > s.layout.btn_play.x and s.layout.btn_live_forward.x + s.layout.btn_live_forward.w < s.layout.btn_volume.x, 'the skips')
        """, width, height));

    [Fact]
    public void TheTimeUnderThePointerIsShown() => Assert.Equal("passed", Timeline("""
        bar({available=294, span=294}) shown(1)
        point(0.5) shown()
        assert(has(s.osc_overlay.data, '−2:27'), 'the time under the pointer')
        point(0.997) shown()
        assert(has(s.osc_overlay.data, '}Live'), 'close to the end it is live')
        point(0.5, -40) shown()
        assert(not has(s.osc_overlay.data, '−'), 'the bubble stayed above the bar')
        -- What the channel does not hold cannot be pointed at.
        bar({available=32, span=1794}) point(0.2) shown()
        assert(has(s.osc_overlay.data, '−0:32'), 'the dim part of the bar')
        """));

    [Fact]
    public void ADragMovesThePictureOnceWhereItEnds() => Assert.Equal("passed", Timeline("""
        bar({available=294, span=294}) shown(1)
        down(0.5) shown()
        assert(near(live.thumb_x, at(0.5)) and has(s.osc_overlay.data, '−2:27'), 'the thumb is not under the pointer')
        point(0.75) shown()
        assert(#sent == 0 and near(live.thumb_x, at(0.75)), 'the picture moved during the drag')
        -- Let go over the picture: no click on it.
        local got = up(0.75, -200)
        assert(got == 'silo-live-seek 73.50', got)
        shown(0.05)
        assert(near(live.thumb_x, at(0.75)), 'the thumb went back while the host answers')
        bar({available=295, span=294}) shown(0.05)
        assert(near(live.thumb_x, at(0.75)), 'the thumb went back for something said before the drag ended')
        bar({at_live=false, behind=74, clock='−1:14', available=294, span=294}) shown()
        assert(near(live.thumb_x, at(1 - 74 / 294)), 'the answer')
        now = now + 1
        down(0.2) assert(up(0.999) == 'silo-live-seek 0.00', 'the end of the bar is live')
        down(0) assert(up(0) == 'silo-live-seek 294.00', 'as far back as the bar goes')
        """));

    [Fact]
    public void LostCaptureOrAFreshPressAbandonsTheDrag() => Assert.Equal("passed", Timeline("""
        bar() shown(1)
        for _, cancel in ipairs({true, false}) do
            point(0.4) down(0.4) shown()
            assert(s.dragging_seek, 'the drag did not start')
            if cancel then
                handlers['osc-mouse-cancel']() shown()
                assert(not s.dragging_seek and not live.asked and live.thumb_x == at(1), 'the cancelled preview stayed')
                assert(not has(s.osc_overlay.data, '−'), 'the cancelled hover stayed')
            end
            handlers['osc-mouse-down'](at(0.7), s.layout.live_bar.y - 200)
            assert(up(0.7, -200) == 'silo-pause-toggle', 'a picture click committed the old drag')
        end
        -- Leaving the window while still captured is not cancellation.
        down(0.5) handlers['osc-mouse-leave']()
        assert(up(0.75, -200) == 'silo-live-seek 448.50', 'the captured release was lost')
        """));

    [Fact]
    public void RetiringTheBarCancelsItsDragAndDisablesSeeking() => Assert.Equal("passed", Timeline("""
        bar() shown(1)
        down(0.5)
        bar({seekable=false, at_live=false, back=false, forward=false}) shown()
        assert(not s.dragging_seek and not live.asked and up(0.5) == '', 'the retired drag committed')
        down(0.25) assert(not s.dragging_seek and up(0.25) == '', 'the retired bar was dragged')
        keys['silo-menu-home']() keys['silo-seek-back']() keys['silo-seek-fwd']()
        assert(#sent == 0 and not live.asked, 'the retired bar accepted a move')
        assert(press('btn_live') == 'silo-live-golive', 'the way back was disabled')
        """));

    [Fact]
    public void TheSkipsAndTheirKeysAreAskedOfTheHost() => Assert.Equal("passed", Timeline("""
        local function key(name) sent = {} keys[name]() return table.concat(sent, '|') end
        handlers['osc-set-seek-intervals']('15', '45')
        bar() shown(1)
        assert(has(s.osc_overlay.data, '}15') and has(s.osc_overlay.data, '}45'), 'the profile\'s steps')
        assert(press('btn_live_back') == 'silo-live-skip back' and press('btn_live_forward') == '', 'at live there is only back')
        bar({at_live=false, back=false, forward=true, behind=1794, clock='−29:54'}) shown()
        assert(press('btn_live_back') == '' and press('btn_live_forward') == 'silo-live-skip forward', 'at the start there is only forward')
        assert(key('silo-menu-home') == 'silo-live-seek earliest', 'Home')
        -- A key brings the controls up, so that what it did is seen.
        s.current_alpha, s.target_alpha, s.visible = 0, 0, false
        assert(key('silo-seek-back') == 'silo-live-skip back' and s.visible, 'the arrow')
        cover({busy=true, status='Tuning'}) shown()
        assert(key('silo-seek-back') == '' and key('silo-menu-home') == '', 'there is nothing to go back in under the cover')
        """));

    [Fact]
    public void WithoutAWindowTheBarIsFullAndNoControl() => Assert.Equal("passed", Timeline("""
        bar({seekable=false, back=false, available=0, span=1}) shown(1)
        assert(live.thumb_x == nil and s.layout.live_behind == nil, 'the fixed bar has a thumb')
        down(0.5) assert(not s.dragging_seek and up(0.5) == '', 'the fixed bar was dragged')
        point(0.5) shown()
        assert(not has(s.osc_overlay.data, '−'), 'the fixed bar tells a time')
        sent = {} keys['silo-menu-home']()
        assert(#sent == 0, 'Home')
        """));

    [Fact]
    public void AHeldBarKeepsTheControlsAndAChangeOfChannelLetsItGo() => Assert.Equal("passed", Timeline("""
        local waits = {}
        mp.add_timeout = function(_, run) waits[#waits + 1] = run return {kill=function() end} end
        s.pause = false
        bar() shown(1)
        down(0.5)
        waits[#waits]()
        assert(s.visible and s.target_alpha == 1, 'the controls went from under the pointer')
        cover({busy=true, status='Tuning'}) shown()
        assert(not s.dragging_seek and up(0.5) == '', 'the last channel\'s drag moved the next')
        cover({on=false}) live.cover_alpha = 0
        down(0.5)
        handlers['osc-live-clear']()
        assert(not s.dragging_seek, 'the library got the drag')
        """));
}
