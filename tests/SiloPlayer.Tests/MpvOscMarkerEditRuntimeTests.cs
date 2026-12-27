namespace SiloPlayer.Tests;

// Production silo-osc.lua executed in the bundled libmpv: the marker editor's draft on the seek bar (official SeekBar.tsx:
// brighter regions, the selected one's handles, the live time while one is dragged).
public sealed partial class MpvOscRuntimeTests
{
    private const string MarkerEditProbe = AutoplayHudProbe + "\n" + """
        function marker_edit(serial, kind, ranges, opening)
            handlers['osc-set-marker-edit']('{"opening":' .. (opening or 3) .. ',"serial":' .. serial .. ',"kind":"' .. kind
                .. '","labels":{"start":"Intro Start","finish":"Intro End"},"ranges":' .. ranges .. '}')
        end
        function marker_start(s)
            s.idle, s.osc_disabled, s.visible, s.current_alpha, s.target_alpha = false, false, true, 1, 1
            s.duration, s.time_pos, s.media_duration = 1000, 900, 1000
            handlers['osc-set-markers']('{"content_id":"c","file_id":1,"intro_start":100,"intro_end":200}')
            marker_edit(0, 'intro', '{"intro":{"start":100,"finish":200},"credits":{"start":950,"finish":990}}')
            osc_test_tick()
            sent = {}
        end
        function at(s, seconds) local sb = s.layout.seek_bar; return sb.x1 + (sb.x2 - sb.x1) * seconds / 1000, sb.draw_y end
        function press(s, seconds)
            local x, y = at(s, seconds)
            handlers['osc-mouse-move'](tostring(x), tostring(y), 'true')
            handlers['osc-mouse-down'](tostring(x), tostring(y), 'single')
        end
        function move(s, seconds) local x, y = at(s, seconds); handlers['osc-mouse-move'](tostring(x), tostring(y), 'true') end
        function release(s, seconds) local x, y = at(s, seconds); handlers['osc-mouse-up'](tostring(x), tostring(y)) end
        function edges() return table.concat(sent_matching('silo-marker-edge'), ';') end
        """;

    private static string RunMarkerEdit(string setup) => CaptureStats(1920, 1080, 1920, 1080, false, setup: setup, rawAss: true,
        windowWidth: 1920, windowHeight: 1080, resultProperty: "user-data/marker-edit", beforeScript: MarkerEditProbe);

    [Fact]
    public void MarkerDraftIsDrawnOverThePlayedPartWithTheSelectedKindsHandles()
    {
        Assert.Equal("true:true:true2:true:back", RunMarkerEdit("""
            local s = osc_test_state
            s.time_pos = 300
            handlers["osc-set-theme"]("E8B86E")
            marker_start(s)
            s.time_pos = 300
            osc_test_render_hud()
            local ass = s.osc_overlay.data
            local played = ass:find('\\1c&H6EB8E8&\\1a&H00&', 1, true)
            local intro = ass:find('\\1c&HFFA251&\\1a&H40&', 1, true)
            local credits = ass:find('\\1c&HFF7AC2&\\1a&H40&', 1, true)
            local ring = ass:find('\\1a&HFF&\\3c&H', 1, true)
            local function edged(data) return select(2, data:gsub('\\1c&H000000&\\1a&H99&', '')) end
            local handles = edged(ass)
            local whole = #s.seek_segments == 1
            handlers['osc-set-marker-edit']('null')
            osc_test_render_hud()
            ass = s.osc_overlay.data
            handles = handles - edged(ass)
            local normal = ass:find('\\1c&HFFA251&\\1a&H8C&', 1, true) and not ass:find('\\1c&HFF7AC2&', 1, true)
            mp.set_property('user-data/marker-edit', table.concat({tostring(played ~= nil and intro ~= nil and intro > played), tostring(credits ~= nil),
                tostring(ring ~= nil) .. handles, tostring(whole), normal and 'back' or 'kept'}, ':'))
            """));
    }

    [Fact]
    public void DraggedHandleFollowsThePointerAndTellsTheHostOncePerTick()
    {
        Assert.Equal("150|silo-marker-edge|3|intro|start|150.000|3|199.5|silo-marker-edge|3|intro|start|199.500|4|0|nil", RunMarkerEdit("""
            local s = osc_test_state
            marker_start(s)
            press(s, 100)
            assert(s.marker_edge_drag == 'start' and not s.dragging_seek, 'The handle did not take the press')
            move(s, 120); move(s, 140); move(s, 150)
            local out = {string.format('%g', math.floor(s.marker_edit.ranges.intro.start + .5))}
            s.marker_edit.ranges.intro.start = 150
            osc_test_tick(); osc_test_tick()
            table.insert(out, edges())
            sent = {}
            -- Past the other end it stops half a second before it.
            move(s, 400)
            table.insert(out, string.format('%g', s.marker_edit.ranges.intro.start))
            release(s, 400)
            table.insert(out, edges())
            table.insert(out, tostring(#sent_matching('silo-seek-absolute')))
            table.insert(out, tostring(s.marker_edge_drag))
            mp.set_property('user-data/marker-edit', table.concat(out, '|'))
            """));
    }

    [Fact]
    public void MarkerReleaseUsesTheLastPointerPositionButAClickDoesNotMoveTheHandle()
    {
        Assert.Equal("silo-marker-edge|3|intro|start|150.000|2;silo-marker-edge|3|intro|start|160.000|3", RunMarkerEdit("""
            local s = osc_test_state
            marker_start(s)
            press(s, 102); release(s, 102)
            press(s, 100); move(s, 120); release(s, 150)
            press(s, 150); release(s, 160)
            mp.set_property('user-data/marker-edit', edges())
            """));
    }

    [Fact]
    public void ALateAnswerNeverPullsADraggedHandleBack()
    {
        Assert.Equal("160:120:100:300", RunMarkerEdit("""
            local s = osc_test_state
            marker_start(s)
            press(s, 100); move(s, 120); osc_test_tick(); move(s, 160)
            local sent_serial = s.marker_edge_serial
            local function start() return string.format('%g', math.floor(s.marker_edit.ranges.intro.start + .5)) end
            marker_edit(sent_serial - 1, 'intro', '{"intro":{"start":120,"finish":200}}')
            local held = start()
            marker_edit(sent_serial, 'intro', '{"intro":{"start":120,"finish":200}}')
            local accepted = start()
            -- A draft opened again starts its own count.
            marker_edit(0, 'intro', '{"intro":{"start":100,"finish":200}}', 5)
            local reopened = start() .. (s.marker_edge_drag and '!' or '')
            marker_edit(0, 'intro', '{"intro":{"start":300,"finish":400}}', 5)
            mp.set_property('user-data/marker-edit', held .. ':' .. accepted .. ':' .. reopened .. ':' .. start())
            """));
    }

    [Fact]
    public void ThePlayheadAndTheRestOfTheBarStillSeekWhileMarkersAreEdited()
    {
        Assert.Equal("nil:true|nil:true|finish:false", RunMarkerEdit("""
            local s = osc_test_state
            marker_start(s)
            local out = {}
            local function try(seconds)
                press(s, seconds)
                table.insert(out, tostring(s.marker_edge_drag) .. ':' .. tostring(s.dragging_seek))
                handlers['osc-mouse-cancel']()
            end
            try(500)
            -- The playhead lies over the start handle: it takes the press, as the official one does.
            s.time_pos = 100; try(100)
            s.time_pos = 900; try(200)
            mp.set_property('user-data/marker-edit', table.concat(out, '|'))
            """));
    }

    [Fact]
    public void AStoredRangePastTheFileKeepsAStartThatCanBeDraggedBack()
    {
        Assert.Equal("start:800", RunMarkerEdit("""
            local s = osc_test_state
            marker_start(s)
            marker_edit(0, 'credits', '{"credits":{"start":1200,"finish":1300}}')
            osc_test_tick()
            press(s, 1000)
            local edge = tostring(s.marker_edge_drag)
            move(s, 800)
            mp.set_property('user-data/marker-edit', edge .. ':' .. string.format('%g', math.floor(s.marker_edit.ranges.credits.start + .5)))
            """));
    }

    [Fact]
    public void TheDraggedHandleShowsItsLiveTimeAndNoSeekPreview()
    {
        Assert.Equal("true:true:true:gone", RunMarkerEdit("""
            local s = osc_test_state
            marker_start(s)
            press(s, 100); move(s, 130)
            osc_test_render_hud()
            local x, y, _, text = hud_event(s.osc_overlay.data, '2:10')
            local label = hud_event(s.osc_overlay.data, 'Intro Start')
            local on_handle = x and math.abs(x - at(s, 130)) <= 1
            local _, times = s.osc_overlay.data:gsub('}2:10', '')
            release(s, 130)
            s.mouse_in_bar, s.mouse_x, s.mouse_y = false, 5, 500
            osc_test_render_hud()
            mp.set_property('user-data/marker-edit', tostring(label ~= nil) .. ':' .. tostring(on_handle) .. ':' .. tostring(times == 1)
                .. ':' .. (hud_event(s.osc_overlay.data, 'Intro Start') and 'kept' or 'gone'))
            """));
    }

    [Fact]
    public void ControlsStayWhileMarkersAreEditedAndThePointerShowsWhereItCanDrag()
    {
        Assert.Equal("true:true:silo-marker-cursor|true,silo-marker-cursor|false:false", RunMarkerEdit("""
            local s = osc_test_state
            marker_start(s)
            handlers['osc-hide']()
            local kept = s.visible == true and s.target_alpha == 1
            move(s, 200); move(s, 500)
            local cursor = table.concat(sent_matching('silo-marker-cursor'), ',')
            -- The saved markers go on deciding the skip pills.
            s.time_pos, s.intro_mode = 120, 'ask'
            marker_edit(0, 'intro', '{"intro":{"start":400,"finish":500}}')
            osc_test_check()
            local pill = s.skip_visible == true and s.skip_target == 200
            handlers['osc-set-marker-edit']('null')
            s.pause = false
            handlers['osc-hide']()
            mp.set_property('user-data/marker-edit', tostring(kept) .. ':' .. tostring(pill) .. ':' .. cursor .. ':' .. tostring(s.visible))
            """));
    }
}
