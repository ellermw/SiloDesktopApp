namespace SiloPlayer.Tests;

/// <summary>A live channel's closed captions in the real script: what is read of the decoder's text, and where it stands.</summary>
public sealed partial class MpvOscRuntimeTests
{
    private const string LiveCaptionSetup = """
        local hear
        local observe, unobserve = mp.observe_property, mp.unobserve_property
        mp.observe_property = function(name, kind, fn)
            if name == 'sub-text/ass-full' then hear = fn return end
            return observe(name, kind, fn)
        end
        mp.unobserve_property = function(fn) if fn == hear then hear = nil return end return unobserve(fn) end
        for name, value in pairs({['sub-font']='Sans', ['sub-font-size']='48', ['sub-color']='#FFFFFF00', ['sub-back-color']='#80102030', ['sub-border-size']='0',
            ['sub-shadow-offset']='0', ['sub-align-y']='bottom', ['sub-margin-y']='22'}) do mp.set_property(name, value) end
        hud({buttons={{id='captions', icon='captions', on=true, enabled=true}}}) cover({on=false}) live.cover_alpha = 0
        -- Rows as the decoder writes them: the row of the screen, the column, the text.
        local function event(from, to, ...)
            local text = {}
            for _, row in ipairs({...}) do
                text[#text + 1] = string.format('{\\an7}{\\pos(%d,%d)}%s', math.floor(38.4 + 9.6 * row[2]), math.floor(28.8 + 15.36 * (row[1] - 1)), row[3])
            end
            return string.format('Dialogue: 0,%s,%s,Default,,0000,0000,0000,,', from, to) .. table.concat(text, '\\N')
        end
        local open = '596:31:23.24'
        local function says(...) hear('sub-text/ass-full', select('#', ...) > 0 and event('0:00:00.24', open, ...) or '') end
        local function hidden(seconds) now = now + (seconds or 0) s.current_alpha, s.target_alpha, s.visible = 0, 0, false osc_test_tick() end
        local function drawn()
            local rows = {}
            for x, y, text in ((live.captions_overlay or {}).data or ''):gmatch('\\an4\\q2\\pos%(([%d%.%-]+),([%d%.%-]+)%)[^}]*}([^\n]*)') do
                rows[#rows + 1] = {x=tonumber(x), y=tonumber(y), text=text}
            end
            return rows
        end
        local function near(a, b) return math.abs(a - b) < 0.6 end
        local function letterbox(mt, mb)
            local native = mp.get_property_native
            local dims = {w=1280, h=720, mt=mt, mb=mb, ml=0, mr=0}
            mp.get_property_native = function(name, fallback)
                if name == 'osd-dimensions' then return dims end
                return native(name, fallback)
            end
            return dims
        end
        """;

    private static string LiveCaptions(string test, int width = 1440, int height = 900) => Live(LiveCaptionSetup + "\n" + test, width, height);

    [Fact]
    public void LiveCaptionsAreReadOnlyWhileTheyAreOn() => Assert.Equal("passed", LiveCaptions("""
        hidden(1)
        assert(not hear and #drawn() == 0, 'they were read before they were asked for')
        handlers['osc-live-captions']('true')
        says({15, 0, 'HELLO THERE.'}) hidden(1)
        assert(#drawn() == 1 and drawn()[1].text == 'HELLO THERE.', 'they are not drawn')
        cover({on=true, busy=true}) shown(1)
        assert(#drawn() == 0, 'they stand over the cover')
        cover({on=false}) shown(1) hidden(1)
        assert(#drawn() == 1, 'they did not come back')
        handlers['osc-live-captions']('false') hidden()
        assert(not hear and #drawn() == 0, 'they stayed')
        handlers['osc-live-captions']('true') says({15, 0, 'HELLO THERE.'}) hidden()
        handlers['osc-live-clear']()
        assert(not hear and live.captions_overlay.data == '', 'they outlived the channel')
        """));

    [Fact]
    public void ADelayedCaptionEnableCannotFollowTheViewerIntoAnotherSession() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-set']('{}', 'first')
        handlers['osc-live-clear']()
        -- The appearance push finished after the surface was cleared.
        handlers['osc-live-captions']('true', 'first')
        assert(not hear, 'captions came on outside live playback')
        handlers['osc-live-set']('{}', 'second')
        handlers['osc-live-captions']('true', 'first')
        assert(not hear and not live.captions.on, 'the old surface enabled captions on the new one')
        handlers['osc-live-captions']('true', 'second')
        assert(hear, 'the new surface could not turn captions on')
        """));

    [Fact]
    public void LiveCaptionsKeepTheirOrderAndWhereEachRowStarts() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        -- What is come upon may still be being typed: it stands where the whole screen of 32 columns is in the middle.
        says({15, 0, 'A SCREEN BEFORE IT.'}) hidden(1)
        assert(near(live.captions.origin, 720 - 16 * live.captions.look.column), 'the first screen')
        -- In the order they are read, whatever order they come in, and without the broadcast's own styling.
        says({15, 8, '{\\i1}It is a short walk.{\\i0}'}, {13, 0, '>> Is it far?'}, {14, 8, '\\h\\h- Not \\{at\\} all. '}) hidden(1)
        local rows = drawn()
        assert(#rows == 3 and rows[1].text == '>> Is it far?' and rows[3].text == 'It is a short walk.', 'the rows')
        assert(rows[2].text == '- Not \\{at\\} all.', rows[2].text)
        local column = (rows[3].x - rows[1].x) / 8
        assert(column > 10 and near(rows[2].x - rows[3].x, 2 * column), 'a row lost its start')
        assert(near(rows[2].y - rows[1].y, rows[3].y - rows[2].y) and rows[2].y > rows[1].y, 'the rows are not one under the other')
        -- One block, in the middle.
        local left, right = math.huge, 0
        for _, line in ipairs(live.captions.lines) do left, right = math.min(left, line.x), math.max(right, line.x + line.width) end
        assert(near(live.captions.origin + (left + right) / 2, 720), 'the block is not in the middle')
        says() hidden()
        assert(#drawn() == 0, 'they stayed after the screen was cleared')
        """));

    [Fact]
    public void LiveCaptionsOfBeforeASeekDoNotStand() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        local number, at = mp.get_property_number, 3
        mp.get_property_number = function(name, default) if name == 'time-pos' then return at end return number(name, default) end
        local function text() hidden() return drawn()[1] and drawn()[1].text end
        local function hears(...) hear('sub-text/ass-full', table.concat({...}, '\n')) return text() end
        live.captions.discontinuity()
        live.captions.restarted()
        -- The newest screen counts, whatever is still said to be open.
        assert(hears(event('0:00:02.84', open, {15, 0, 'FIRST.'}), event('0:00:04.24', open, {15, 0, 'SECOND.'}), event('0:00:03.24', open, {15, 0, 'FIRST AGAIN.'})) == 'SECOND.', tostring(text()))
        -- Forward past what was never read: what stood before the seek is over.
        at = 60
        live.captions.discontinuity()
        live.captions.restarted()
        assert(text() == nil, 'the last screen from before the seek stands')
        assert(hears(event('0:00:04.24', open, {15, 0, 'SECOND.'}), event('0:01:01.00', open, {15, 0, 'NEW.'})) == 'NEW.', 'the first screen after the seek')
        -- Back to where a screen had its end: it is known.
        at = 45
        live.captions.discontinuity()
        live.captions.restarted()
        assert(hears(event('0:00:44.00', '0:00:46.00', {15, 0, 'KNOWN.'}), event('0:00:04.24', '0:01:00.00', {15, 0, 'SECOND.'})) == 'KNOWN.', 'a screen that is known')
        """));

    [Fact]
    public void BufferRecoveryKeepsAnOpenScreenUntilItsMediaTimeLimit() => Assert.Equal("passed", LiveCaptions("""
        local number, at = mp.get_property_number, 10
        mp.get_property_number = function(name, default) if name == 'time-pos' then return at end return number(name, default) end
        handlers['osc-live-captions']('true')
        hear('sub-text/ass-full', event('0:00:10.00', open, {15, 0, 'STILL HERE'})) hidden(1)
        at = 12
        live.captions.restarted() hidden(30)
        assert(#drawn() == 1, 'buffering or time spent paused cleared the screen')
        at = 25.9 hidden(1)
        assert(#drawn() == 1, 'screen expired early')
        at = 26 hidden(1)
        assert(#drawn() == 0, 'open screen outlived its limit')
        """));

    [Fact]
    public void ASeekReadsTheCurrentOpenScreenInsteadOfReplayingTheCache() => Assert.Equal("passed", LiveCaptions("""
        local number, property, at = mp.get_property_number, mp.get_property, 9
        local snapshot = event('0:00:10.00', open, {15, 0, 'CURRENT'})
        mp.get_property_number = function(name, default) if name == 'time-pos' then return at end return number(name, default) end
        mp.get_property = function(name, default) if name == 'sub-text/ass-full' then return snapshot end return property(name, default) end
        handlers['osc-live-captions']('true')
        hear('sub-text/ass-full', event('0:00:08.00', open, {15, 0, 'BEFORE'})) hidden(1)
        live.captions.discontinuity() hidden()
        assert(#drawn() == 0, 'kept pre-seek text')
        at = 12 live.captions.restarted() hidden()
        assert(#drawn() == 1 and drawn()[1].text == 'CURRENT', 'lost the open screen at the landing point')
        live.captions.discontinuity() at = 60 live.captions.restarted() hidden()
        assert(#drawn() == 0, 'an old open screen survived a long jump')
        """));

    [Fact]
    public void AnOlderOpenScreenCannotReturnWhenItsReplacementEnds() => Assert.Equal("passed", LiveCaptions("""
        local number, property, at = mp.get_property_number, mp.get_property, 15
        local old = event('0:00:10.00', open, {15, 0, 'OLD'})
        local both = old .. '\n' .. event('0:00:14.00', '0:00:16.00', {15, 0, 'NEW'})
        local snapshot = both
        mp.get_property_number = function(name, default) if name == 'time-pos' then return at end return number(name, default) end
        mp.get_property = function(name, default) if name == 'sub-text/ass-full' then return snapshot end return property(name, default) end
        handlers['osc-live-captions']('true')
        live.captions.discontinuity()
        hear('sub-text/ass-full', event('0:00:30.00', open, {15, 0, 'BEFORE SEEK'}))
        live.captions.restarted() hidden(1)
        assert(#drawn() == 1 and drawn()[1].text == 'NEW', 'wrong screen at the landing point')
        at, snapshot = 17, old
        live.captions.discontinuity() live.captions.restarted() hidden(1)
        assert(#drawn() == 0, 'a forward seek revived a superseded screen')
        at, snapshot = 15, both
        live.captions.discontinuity() live.captions.restarted() hidden(1)
        assert(#drawn() == 1 and drawn()[1].text == 'NEW', 'lost the replacement on seeking back')
        at, snapshot = 16, old
        live.captions.restarted() -- buffering, not another seek
        hear('sub-text/ass-full', snapshot) hidden(1)
        assert(#drawn() == 0, 'a superseded open screen returned')
        at = 11
        live.captions.discontinuity() live.captions.restarted() hidden(1)
        assert(#drawn() == 1 and drawn()[1].text == 'OLD', 'backward seek lost the earlier screen')
        at = 14 hidden(1)
        assert(#drawn() == 0, 'the earlier screen played past its replacement')
        -- Five updates a second for 110 seconds, still inside the rewind window.
        bar({span=114, available=114})
        for i = 1, 550 do
            at = 17 + i / 5
            local start = string.format('0:%02d:%02d.%d0', math.floor(at / 60), math.floor(at) % 60, (i % 5) * 2)
            hear('sub-text/ass-full', event(start, open, {15, 0, 'UPDATE ' .. i}))
        end
        hidden(1)
        assert(drawn()[1].text == 'UPDATE 550', 'later updates were not received')
        at = 17
        live.captions.discontinuity() live.captions.restarted() hidden(1)
        assert(#drawn() == 0, 'rewinding after many updates revived a superseded screen')
        live.captions.new_file() live.captions.restarted() hidden(1)
        assert(#drawn() == 1 and drawn()[1].text == 'OLD', 'a previous file suppressed the new screen')
        """));

    [Fact]
    public void TrimmingKeepsReplacementsAcrossStallsAndWindowGrowth() => Assert.Equal("passed", LiveCaptions("""
        local number, property, at, snapshot = mp.get_property_number, mp.get_property, 0, ''
        mp.get_property_number = function(name, default) if name == 'time-pos' then return at end return number(name, default) end
        mp.get_property = function(name, default) if name == 'sub-text/ass-full' then return snapshot end return property(name, default) end
        handlers['osc-live-captions']('true')
        local function stamp(t) return string.format('0:%02d:%02d.00', math.floor(t / 60), t % 60) end
        local function check(span, retained, old, replacement, latest, landing, expanded)
            at, snapshot = retained - 40, ''
            live.captions.new_file() live.captions.restarted()
            bar({span=span, retained_start=10})
            hear('sub-text/ass-full', event(stamp(at), open, {15, 0, 'LONG GONE'}))
            at, snapshot = old, event(stamp(old), open, {15, 0, 'OLD'})
            hear('sub-text/ass-full', snapshot)
            at = replacement
            hear('sub-text/ass-full', event(stamp(at), stamp(landing), {15, 0, 'NEW'}))
            bar({span=span, retained_start=retained})
            at = latest
            hear('sub-text/ass-full', event(stamp(at), open, {15, 0, 'LATEST'}))
            assert(live.captions.starts[1] == old, 'did not trim just the unreachable history')
            if expanded then bar({span=expanded, retained_start=retained}) end
            at = landing
            live.captions.discontinuity() live.captions.restarted() hidden(1)
            assert(#drawn() == 0, 'a seek to ' .. landing .. ' revived the old screen')
        end
        -- Stalled playlists ending at 600 and 230, with six and thirty seconds of hold-back.
        check(114, 478, 466, 468, 599, 480)
        check(90, 110, 110, 111, 225, 112)
        -- A heartbeat expands the same load's window after the trim.
        check(60, 90, 105, 110, 205, 112, 120)
        """));

    [Fact]
    public void LiveCaptionsBeingTypedStayWhereTheyBegan() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        local x, foot
        for _, text in ipairs({'>>', '>> GOOD EVEN', '>> GOOD EVENING, AND WELCOME.'}) do
            says({15, 0, text}) hidden(0.2)
            local row = drawn()[1]
            x, foot = x or row.x, foot or row.y
            assert(row.x == x and row.y == foot, 'the row moved as it was typed')
        end
        -- It moves up, and the row under it has no letters yet.
        says({14, 0, '>> GOOD EVENING, AND WELCOME.'}) hidden(0.2)
        local up = drawn()[1]
        assert(up.x == x and up.y < foot, 'the row did not make room')
        for _, text in ipairs({'TH', 'THE FERRY IS LATE AGAIN.'}) do
            says({14, 0, '>> GOOD EVENING, AND WELCOME.'}, {15, 0, text}) hidden(0.2)
            local rows = drawn()
            assert(rows[1].x == x and rows[1].y == up.y and rows[2].x == x and rows[2].y == foot, 'the rows moved')
        end
        """));

    [Fact]
    public void AddingCaptionRowsBelowKeepsTheGridAnchorWhileTheyFit() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        says({12, 0, 'FIRST'}) hidden(1)
        local first = drawn()[1].y
        says({12, 0, 'FIRST'}, {13, 0, 'SECOND'}) hidden(0.2)
        local pair = drawn()
        assert(#pair == 2 and pair[1].y == first, 'row 13 moved row 12')
        says({12, 0, 'FIRST'}, {13, 0, 'SECOND'}, {14, 0, 'TH'}) hidden(0.2)
        local rows = drawn()
        assert(#rows == 3 and rows[1].y == first and rows[2].y == pair[2].y, 'row 14 moved the earlier rows')
        """, 1280, 720));

    [Fact]
    public void RollUpCaptionsAboveTheFootStayPutAsTheNextRowStarts() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        local function screen(...)
            says(...) hidden(0.2)
            return drawn()
        end
        local dims = letterbox(0, 0)
        for _, margin in ipairs({0, 90}) do
            dims.mt, dims.mb = margin, margin
            screen({13, 0, 'FIRST LINE.'})
            local up = screen({12, 0, 'FIRST LINE.'})
            local typed = screen({12, 0, 'FIRST LINE.'}, {13, 0, 'TH'})
            assert(#typed == 2 and typed[1].y == up[1].y, 'first roll moved as typing began')

            for base = 13, 14 do
                local full = screen({base-1, 0, 'FIRST LINE.'}, {base, 0, 'THE NEXT.'})
                up = screen({base-1, 0, 'THE NEXT.'})
                typed = screen({base-1, 0, 'THE NEXT.'}, {base, 0, 'MO'})
                assert(#typed == 2 and full[1].y == up[1].y and typed[1].y == up[1].y, 'two-row roll at ' .. base)

                full = screen({base-2, 0, 'FIRST LINE.'}, {base-1, 0, 'THE NEXT.'}, {base, 0, 'MORE.'})
                up = screen({base-2, 0, 'THE NEXT.'}, {base-1, 0, 'MORE.'})
                typed = screen({base-2, 0, 'THE NEXT.'}, {base-1, 0, 'MORE.'}, {base, 0, 'AN'})
                assert(#typed == 3, 'missing incoming row')
                for i = 1, 2 do
                    assert(full[i].y == up[i].y and typed[i].y == up[i].y, 'three-row roll at ' .. base)
                end
            end
        end

        local function fill(base, count, finishOnRoll)
            local rows, unpack = {{base, 0, finishOnRoll and 'L' or 'FIRST LINE.'}}, table.unpack or unpack
            screen(rows[1])
            for n = 2, count do
                for _, row in ipairs(rows) do row[1] = row[1] - 1 end
                if finishOnRoll then rows[n - 1][3] = 'L' .. (n - 1) .. ' DONE.' end
                local up = screen(unpack(rows))
                rows[n] = {base, 0, finishOnRoll and 'L' or 'L' .. n}
                local typed = screen(unpack(rows))
                assert(#up == n - 1 and #typed == n, 'missing row while filling at ' .. base)
                for i = 1, n - 1 do
                    assert(typed[i].y == up[i].y, 'row ' .. i .. ' moved as row ' .. n .. ' started at base ' .. base)
                end
            end
        end
        for _, size in ipairs({'48', '64'}) do
            mp.set_property('sub-font-size', size)
            for _, margin in ipairs({0, 90}) do
                dims.mt, dims.mb = margin, margin
                fill(14, 3)
                fill(13, 4)
                fill(14, 3, true)
                fill(13, 4, true)
            end
        end
        """, 1280, 720));

    [Theory]
    [InlineData(1440, 900)]
    [InlineData(620, 480)]
    public void LiveCaptionsStandClearOfTheControls(int width, int height) => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        says({14, 0, '>> GOOD EVENING.'}, {15, 0, 'THE FERRY IS LATE AGAIN.'}) hidden(1)
        local step = drawn()[2].y - drawn()[1].y
        local low = drawn()[2].y
        assert(near(low + step / 2, s.osd_height - 22 * s.osd_height / 720), 'they are not at the foot of the window')
        shown(0.1)
        local between = drawn()[2].y
        shown(0.2)
        local high = drawn()[2].y
        assert(high < between and between < low, 'they did not go there step by step')
        assert(high + step / 2 < live.head_top, 'the controls stand over them')
        assert(drawn()[1].x > 0, 'they left the window')
        -- The controls fade: nothing is drawn over them.
        now = now + 0.1 s.target_alpha, s.visible = 0, false osc_test_tick()
        assert(s.current_alpha > 0 and drawn()[2].y == high, 'they came down over the controls')
        hidden(0.1) hidden(0.2)
        assert(near(drawn()[2].y, low), 'they did not come back down')
        -- What was put at the top of the picture stays there.
        says({1, 0, '[APPLAUSE]'}, {2, 4, 'Thank you.'}) hidden()
        local top = drawn()[1].y
        assert(top < s.osd_height / 4, 'they are not at the top')
        shown(1)
        assert(drawn()[1].y == top, 'they went away from the top')
        """, width, height));

    [Fact]
    public void IsolatedCaptionsKeepTheirAuthoredHeight() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        says({6, 12, 'SAME'}) hidden(1)
        local middle = drawn()[1].y
        says({15, 12, 'SAME'}) hidden(1)
        local foot = drawn()[1].y
        assert(middle > 200 and middle < 360 and foot > 600, 'isolated rows lost their vertical positions')
        """, 1280, 720));

    [Fact]
    public void LetterboxedUpperCaptionRowsKeepTheirAuthoredHeights() => Assert.Equal("passed", LiveCaptions("""
        letterbox(90, 90)
        handlers['osc-live-captions']('true')
        local last = 0
        for row = 1, 3 do
            says({row, 12, 'SAME'}) hidden(1)
            local y, half = drawn()[1].y, live.captions.look.step / 2
            assert(y - half >= 90 and y + half <= 630, 'caption outside the picture')
            assert(y > last, 'letterboxing collapsed distinct upper rows')
            last = y
        end
        """, 1280, 720));

    [Fact]
    public void ChangingPictureMarginsRepositionsUnchangedCaptions() => Assert.Equal("passed", LiveCaptions("""
        local dims = letterbox(0, 0)
        handlers['osc-live-captions']('true')
        says({1, 12, 'TOP'}, {12, 12, 'LOW'}) hidden(1)
        local top = drawn()[1].y
        dims.mt = 90
        hidden(1)
        assert(near(drawn()[1].y, top + 90), 'upper row stayed in the new black bar')
        local low = drawn()[2].y
        dims.mb = 90
        hidden(1)
        assert(drawn()[2].y < low and near(drawn()[1].y, top + 90), 'bottom margin change was ignored')
        """, 1280, 720));

    [Fact]
    public void PortraitLetterboxChangesMoveUnchangedCaptionsWithThePicture() => Assert.Equal("passed", LiveCaptions("""
        local dims = letterbox(656, 656)
        dims.w, dims.h = 1080, 1920
        handlers['osc-live-captions']('true')
        says({1, 12, 'TOP'}, {14, 12, 'LOW'}) hidden(1)
        local before = drawn()
        dims.mt, dims.mb = 735, 735
        hidden(1)
        local rows, half = drawn(), live.captions.look.step / 2
        assert(near(rows[1].y, before[1].y + 79) and rows[1].y - half >= 735, 'top stayed in the black bar')
        assert(rows[2].y < before[2].y and rows[2].y + half <= 1920 - 735, 'lower margin ignored')
        dims.mt, dims.mb = 900, 900
        says({1, 12, 'TOP'}, {2, 12, 'NEXT'}) hidden(1)
        assert(near(live.captions.look.step, 2 * half) and drawn()[2].y + half <= 1020, 'the inset crowded out a line')
        local upper = drawn()
        says({1, 12, 'TOP'}, {2, 12, 'NEXT'}, {15, 12, 'FOOT'}) hidden(1)
        rows = drawn()
        assert(#rows == 3 and near(rows[3].y + half, 1920 - live.captions.look.margin), 'lost the window foot')
        assert(near(live.captions.look.step, 2 * half) and rows[1].y - half >= 900 and rows[2].y + half <= 1020, 'foot pushed upper rows into the bars')
        says({1, 12, 'TOP'}, {2, 12, 'NEXT'}) hidden(1)
        for i = 1, 2 do
            assert(near(rows[i].y, upper[i].y) and near(drawn()[i].y, upper[i].y), 'foot moved an upper row')
        end
        -- Two separate upper groups need a blank line as well, even with a foot caption.
        says({1, 12, 'TOP'}, {4, 12, 'NEXT'}, {15, 12, 'FOOT'}) hidden(1)
        rows, half = drawn(), live.captions.look.step / 2
        assert(rows[1].y - half >= 899.9 and rows[2].y + half <= 1020.1 and rows[2].y - rows[1].y >= 4 * half - 0.1, 'upper groups did not fit')
        """, 1080, 1920));

    [Fact]
    public void AddingRowSevenKeepsRowFiveAndTheBlankLine() => Assert.Equal("passed", LiveCaptions("""
        letterbox(90, 90)
        handlers['osc-live-captions']('true')
        says({5, 12, 'UPPER'}) hidden(1)
        local upper = drawn()[1].y
        says({5, 12, 'UPPER'}, {7, 12, 'LOWER'}) hidden(1)
        local rows = drawn()
        assert(near(rows[1].y, upper), 'row five moved when row seven appeared')
        assert(near(rows[2].y - rows[1].y, 2 * live.captions.look.step), 'lost the intervening blank row')
        """, 1280, 720));

    [Fact]
    public void ACaptionBlockFollowsItsRowsAcrossRowFiveAndNearTheBottomInBothDirections() => Assert.Equal("passed", LiveCaptions("""
        letterbox(90, 90)
        handlers['osc-live-captions']('true')
        local function block(first)
            says({first, 12, 'UPPER'}, {first + 2, 12, 'LOWER'}) hidden(1)
            return drawn()
        end
        for _, first in ipairs({5, 11}) do
            local upper = block(first)
            local lower = block(first + 1)
            local back = block(first)
            for i = 1, 2 do
                assert(lower[i].y > upper[i].y and lower[i].y > back[i].y and near(back[i].y, upper[i].y), 'row moved the wrong way')
            end
        end
        """, 1280, 720));

    [Fact]
    public void AGroupSpanningThePictureKeepsBothAnchorsAndItsBlankRows() => Assert.Equal("passed", LiveCaptions("""
        letterbox(0, 0)
        mp.set_property('sub-font-size', '24')
        handlers['osc-live-captions']('true')
        says({5, 12, 'TOP'}) hidden(1)
        local top = drawn()[1].y
        says({5, 12, 'TOP'}, {7, 12, 'A'}, {9, 12, 'B'}, {11, 12, 'C'}, {13, 12, 'D'}, {15, 12, 'FOOT'}) hidden(1)
        local rows, step = drawn(), live.captions.look.step
        assert(#rows == 6 and near(rows[1].y, top) and near(rows[6].y + step / 2, 698), 'lost an anchor')
        for i = 2, #rows do assert(rows[i].y - rows[i-1].y >= 2 * step - 0.2, 'lost a blank row') end
        """, 1280, 720));

    [Fact]
    public void WiderCaptionGapsNeverReduceSeparation() => Assert.Equal("passed", LiveCaptions("""
        letterbox(90, 90)
        handlers['osc-live-captions']('true')
        for _, size in ipairs({'48', '96'}) do
            mp.set_property('sub-font-size', size)
            local function separation(row)
                says({1, 12, 'TOP'}, {row, 12, 'LOW'}) hidden(1)
                local rows = drawn()
                return rows[2].y - rows[1].y
            end
            local adjacent = separation(2)
            local blank = separation(3)
            local wider = separation(4)
            assert(near(adjacent, live.captions.look.step) and near(blank, 2 * adjacent), 'lost the blank line')
            assert(wider >= blank - 0.2, 'a wider gap moved the lower caption up')
        end
        """, 1280, 720));

    [Fact]
    public void ADistantLowerCaptionDoesNotMoveTheMiddleRow() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        says({6, 12, 'MIDDLE'}) hidden(1)
        local middle = drawn()[1].y
        says({6, 12, 'MIDDLE'}, {15, 12, 'FOOT'}) hidden(1)
        local rows = drawn()
        assert(#rows == 2 and near(rows[1].y, middle) and rows[2].y > 600, 'a distant lower row moved the middle row')
        """, 1280, 720));

    [Fact]
    public void SeparateCaptionGroupsAndBlankRowsKeepTheirPlaces() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        says({2, 12, 'TOP'}, {13, 12, 'LOW'}, {15, 12, 'FOOT'}) hidden(1)
        local rows, step = drawn(), live.captions.look.step
        assert(#rows == 3 and rows[1].y < 150 and rows[3].y > 600, 'mixed positions collapsed')
        assert(near(rows[3].y - rows[2].y, 2 * step), 'lost the empty row')
        shown(1)
        assert(drawn()[1].y == rows[1].y and drawn()[3].y < live.head_top, 'the wrong group moved')
        """, 1280, 720));

    [Fact]
    public void TopCaptionBoxesClearTheExitAndChannelCard() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        local function check()
            shown(1)
            local c, rows = live.captions, drawn()
            assert(#rows > 0, 'top caption disappeared')
            for i, row in ipairs(rows) do
                for _, button in ipairs({s.layout.btn_exit, s.layout.live_card}) do
                    assert(row.x - c.look.pad >= button.x + button.w or row.x + c.lines[i].width + c.look.pad <= button.x
                        or row.y - c.look.step / 2 >= button.y + button.h, 'caption overlaps a top button')
                end
            end
        end
        says({1, 0, ('W'):rep(32)}) check()
        says({1, 24, 'RIGHT'}, {2, 0, 'LEFT'}) check()
        """, 1280, 720));

    [Fact]
    public void UnbrokenCaptionTokensFitBesideTheTray() => Assert.Equal("passed", LiveCaptions("""
        mp.set_property('sub-font-size', '96')
        handlers['osc-live-captions']('true')
        local word = ('W'):rep(32)
        local function check(width)
            hidden(1)
            local c, parts = live.captions, {}
            for i, row in ipairs(drawn()) do
                if row.text ~= 'LEFT' then
                    if word:sub(1, 1) ~= 'W' then assert(row.text:gsub('É', '') == '', 'split a UTF-8 character') end
                    parts[#parts + 1] = row.text
                end
                assert(row.x >= c.look.pad and row.x + c.lines[i].width + c.look.pad <= width, 'clipped caption box')
                assert(row.y - c.look.step / 2 >= 0 and row.y + c.look.step / 2 <= 720, 'clipped continuation')
            end
            assert(#parts > 1 and table.concat(parts) == word, 'lost or failed to wrap a wide token')
        end
        says({15, 0, word}) check(1280)
        handlers['osc-live-browsing']('true', '0.35', '0')
        word = ('É'):rep(24)
        says({14, 0, 'LEFT'}, {15, 8, word}) check(832)
        """, 1280, 720));

    [Fact]
    public void TallCaptionScreensFitAboveTheHudAndInsideThePicture() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        local screen, unpack = {}, table.unpack or unpack
        for i = 1, 15 do screen[i] = {i, 0, 'ROW ' .. i} end
        says(unpack(screen)) hidden(1)
        local function check(bottom)
            local rows, step = drawn(), live.captions.look.step
            assert(#rows >= 15 and rows[1].y >= step / 2 and rows[#rows].y + step / 2 <= bottom, 'tall screen clipped')
            for i = 2, #rows do assert(rows[i].y - rows[i-1].y >= step - 0.2, 'rows overlap') end
        end
        check(720)
        shown(1) check(live.head_top)
        mp.set_property('sub-font-size', '96')
        screen[15] = {15, 0, ('W'):rep(32)}
        says(unpack(screen)) shown(1) check(live.head_top)
        handlers['osc-live-browsing']('true', '0', '0.4')
        hidden(1) check(432)
        """, 1280, 720));

    [Fact]
    public void LiveCaptionsTakeTheProfilesLook() => Assert.Equal("passed", LiveCaptions("""
        handlers['osc-live-captions']('true')
        says({15, 0, 'HELLO THERE.'}) hidden(1)
        local ass = live.captions_overlay.data
        -- 48 of 720 lines, in the largest frame of 16 by 9 the window holds.
        assert(has(ass, '\\fs54\\fnsans-serif') and has(ass, '\\1c&H00FFFF&\\1a&H00&'), 'the font: ' .. ass)
        assert(has(ass, '302010') and has(ass, '\\p1'), 'the box: ' .. ass)
        mp.set_property('sub-back-color', '#80000000') mp.set_property('sub-shadow-offset', '2') mp.set_property('sub-font', 'Monospace')
        mp.set_property('sub-align-y', 'top')
        -- Said again by the host when the look has changed.
        handlers['osc-live-captions']('true') hidden()
        ass = live.captions_overlay.data
        assert(not has(ass, '\\p1') and has(ass, '\\shad2.25') and has(ass, '\\fnmonospace') and drawn()[1].y < 100, 'the new look: ' .. ass)
        """));

    [Fact]
    public void LiveCaptionsWiderThanTheWindowGoOnUnderThemselves() => Assert.Equal("passed", LiveCaptions("""
        mp.set_property('sub-font-size', '96')
        handlers['osc-live-captions']('true')
        says({14, 0, '>> GOOD EVENING, AND WELCOME ABOARD.'}, {15, 0, 'HELLO.'}) hidden(1)
        local rows = drawn()
        assert(#rows == 3 and rows[1].text .. ' ' .. rows[2].text == '>> GOOD EVENING, AND WELCOME ABOARD.' and rows[2].x == rows[1].x, 'the row was not broken')
        for _, line in ipairs(live.captions.lines) do assert(live.captions.origin + line.x + line.width <= 1440, 'a row leaves the window') end
        """));
}
