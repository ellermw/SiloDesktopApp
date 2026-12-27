namespace SiloPlayer.Tests;

/// <summary>A scheduled channel's logo over the picture: the real script in the bundled mpv.</summary>
public sealed partial class MpvOscRuntimeTests
{
    // A letterboxed picture with a program on, and a logo the host has up in its bottom right corner.
    private const string LogoSetup = """
        local margins, subs = {l=0, r=0, t=45, b=45}, {}
        local before = mp.get_property_native
        mp.get_property_native = function(name, fallback)
            if name == 'osd-dimensions' then return {w=1440, h=900, ml=margins.l, mr=margins.r, mt=margins.t, mb=margins.b} end
            if name == 'video-out-params/aspect' then return margins.aspect or 1.7778 end
            if name == 'sub-text' or name == 'sub-start' or name == 'sub-text/ass' or name == 'sub-visibility' or name == 'sub-align-y' then return subs[name] end
            return before(name, fallback)
        end
        local function logo(more)
            local data = {serial=1, up=true, corner='bottom_right', anchor='picture', width=9, margin_x=4, margin_y=4, shift_x=0, shift_y=0}
            for key, value in pairs(more or {}) do data[key] = value end
            handlers['osc-live-logo'](json.format_json(data))
        end
        local function image(box, of, revision)
            handlers['osc-live-logo-image'](of or '1', 'C:/logo.bgra', '134', '70', '536', '2', '130', '66', tostring(box or 130), '10', revision or '0')
        end
        -- Time goes by, with the controls away unless they are asked for.
        local function pass(seconds, controls)
            for _ = 1, math.ceil(seconds / 0.1 - 0.001) do
                now = now + 0.1
                local alpha = controls and 1 or 0
                s.current_alpha, s.target_alpha, s.visible = alpha, alpha, controls or false
                osc_test_tick()
            end
        end
        local function step() return bitmaps[23] and math.floor(bitmaps[23].offset / (536 * 70) + 0.5) + 1 or 0 end
        -- A program with its first picture, once its cover has gone.
        local function started() on_air() pass(0.5) end
        """;

    private static string Logo(string test) => Scheduled(LogoSetup + "\n" + test);

    [Fact]
    public void TheLogoFadesInOverTheFittedPictureAtTheSizeOfItsShare() => Assert.Equal("passed", Logo("""
        started()
        sent = {}
        logo() pass(0.1)
        assert(has(table.concat(sent, '|'), 'silo-live-logo-box 130'), 'the size was not asked for: ' .. table.concat(sent, '|'))
        assert(not bitmaps[23], 'drawn before its image')
        image()
        pass(0.5)
        assert(step() >= 4 and step() <= 6, 'not half way through its fade: ' .. step())
        pass(0.7)
        assert(step() == 10, 'not full: ' .. step())
        local at = bitmaps[23]
        -- 4 % of the picture's 1440 from its right and bottom edges, the shadow's two pixels outside.
        assert(at.x == 1250 and at.y == 729 and at.dw == 134 and at.dh == 70, 'it stands at ' .. at.x .. ',' .. at.y .. ' ' .. at.dw .. 'x' .. at.dh)
        sent = {} pass(0.5)
        assert(not has(table.concat(sent, '|'), 'logo-box'), 'the same size was asked for again')
        -- The host no longer has it up: it fades for a second and goes.
        logo({up=false}) pass(0.5)
        assert(step() >= 4 and step() <= 6, 'it did not fade out: ' .. step())
        pass(0.7)
        assert(not bitmaps[23], 'it stayed')
        """));

    [Theory]
    [InlineData("top_left", 56, 101)]
    [InlineData("top_right", 1250, 101)]
    [InlineData("bottom_left", 56, 729)]
    public void EachCornerIsTheSameInEveryLanguage(string corner, int x, int y) => Assert.Equal("passed", Logo($$"""
        started()
        logo({corner='{{corner}}'}) image() pass(1.2)
        assert(bitmaps[23].x == {{x}} and bitmaps[23].y == {{y}}, 'it stands at ' .. bitmaps[23].x .. ',' .. bitmaps[23].y)
        """));

    [Fact]
    public void TheControlsAndTheCoverKeepItAway() => Assert.Equal("passed", Logo("""
        started() logo() image() pass(1.2)
        pass(0.4, true)
        assert(not bitmaps[23], 'it stands over the controls')
        pass(0.6)
        assert(step() >= 5 and step() <= 7, 'it did not fade back: ' .. step())
        pass(0.6)
        cover({busy=true}) pass(0.1)
        assert(not bitmaps[23], 'it stands over the cover of the next program')
        program({on=false}) cover({on=false}) logo() pass(1.2)
        assert(not bitmaps[23], 'a live channel has a logo')
        """));

    [Fact]
    public void ASubtitleLineInItsHalfTakesItAwayAndItWaitsForTheGap() => Assert.Equal("passed", Logo("""
        started() logo() image() pass(1.2)
        subs['sub-text'], subs['sub-text/ass'] = 'Where are we?', 'Where are we?'
        pass(0.4)
        assert(not bitmaps[23], 'it stands over a line at the bottom')
        subs = {}
        pass(0.7)
        assert(not bitmaps[23], 'it came back between two lines')
        pass(1.6)
        assert(step() == 10, 'it did not come back: ' .. step())
        -- A line at the top, by its own alignment, is nobody's business down here.
        subs['sub-text'], subs['sub-text/ass'] = 'A sign', '{\\an8}A sign'
        pass(0.5)
        assert(step() == 10, 'a line at the top took the logo at the bottom')
        logo({corner='top_left'}) pass(0.5)
        assert(not bitmaps[23], 'it stands over a line at the top')
        -- Subtitles set to the top, and a picture-based line, which has a time and no words.
        subs = {['sub-start'] = 4, ['sub-align-y'] = 'top'}
        pass(2.5)
        assert(not bitmaps[23], 'a picture line was not seen')
        subs['sub-visibility'] = false
        pass(2.5)
        assert(step() == 10, 'hidden subtitles kept it away')
        """));

    [Fact]
    public void TheTuneAcknowledgmentWaitsForTheBitmapAndAnUnobstructedCorner() => Assert.Equal("passed", Logo("""
        started() sent = {}
        logo({tune=true}) pass(1.2)
        assert(not has(table.concat(sent, '|'), 'logo-shown'), 'acknowledged without a bitmap')
        subs['sub-text'] = 'Still speaking'
        image() pass(1.2)
        assert(not bitmaps[23] and not has(table.concat(sent, '|'), 'logo-shown'), 'acknowledged under a subtitle')
        subs = {} pass(0.6)
        assert(not has(table.concat(sent, '|'), 'logo-shown'), 'acknowledged between lines')
        pass(1.6)
        assert(step() == 10 and has(table.concat(sent, '|'), 'silo-live-logo-shown 1'), 'never acknowledged')
        sent = {} pass(1)
        assert(not has(table.concat(sent, '|'), 'logo-shown'), 'acknowledged twice')
        """));

    [Fact]
    public void AReturnedOverlayErrorIsNotASuccessAndTheSameStepIsRetried() => Assert.Equal("passed", Logo("""
        started() logo() image()
        local native, attempts = mp.command_native, 0
        mp.command_native = function(cmd)
            if cmd.name == 'overlay-add' and cmd.id == 23 and cmd.offset == 9 * 536 * 70 then
                attempts = attempts + 1
                if attempts == 1 then return nil, 'cannot map bitmap' end
            end
            return native(cmd)
        end
        pass(1)
        assert(attempts == 1 and not live.screen_logo.shown and not bitmaps[23], 'cached a failed overlay')
        pass(0.6)
        assert(attempts == 2 and step() == 10 and live.screen_logo.shown, 'did not retry the final step')
        """));

    [Fact]
    public void ThreeFailedDrawsRecoverAtTheSameSizeAfterACooldown() => Assert.Equal("passed", Logo("""
        started() logo() pass(0.1)
        sent = {} image()
        local native, attempts = mp.command_native, 0
        mp.command_native = function(cmd)
            if cmd.name == 'overlay-add' and cmd.id == 23 then
                attempts = attempts + 1
                if attempts <= 3 then return nil, 'cannot map bitmap' end
            end
            return native(cmd)
        end
        pass(1.2)
        assert(attempts == 3 and not bitmaps[23], 'did not back off after three failures')
        pass(1.2)
        assert(attempts == 4 and step() == 10, 'did not recover the current image')
        assert(not has(table.concat(sent, '|'), 'logo-box'), 'requested another bitmap')
        """));

    [Fact]
    public void ReceiptIsIndependentOfVisibilityAndCanBeRepeatedWithoutReplacingTheBitmap() => Assert.Equal("passed", Logo("""
        started() logo({up=false}) pass(0.1)
        sent = {} image(130, '1', '3')
        local accepted = live.screen_logo.image
        assert(accepted and has(table.concat(sent, '|'), 'silo-live-logo-received 1 130 3'), 'missing receipt while hidden')
        sent = {} image(130, '1', '3')
        assert(live.screen_logo.image == accepted and has(table.concat(sent, '|'), 'silo-live-logo-received 1 130 3'), 'lost receipt could not be retried')
        sent = {} image(65, '1', '2') image(130, '2', '4')
        assert(live.screen_logo.image == accepted and not has(table.concat(sent, '|'), 'logo-received'), 'accepted a stale bitmap')
        """));

    [Fact]
    public void AClosedPlayersLateBitmapCannotReplaceTheNewOneAtTheSameSize() => Assert.Equal("passed", Logo("""
        started() logo() pass(0.1)
        handlers['osc-live-clear']()
        image()
        assert(not live.screen_logo.image, 'retained a retired image after clear')
        started() sent = {}
        logo({serial=2}) image() pass(0.2)
        assert(not bitmaps[23] and has(table.concat(sent, '|'), 'silo-live-logo-box 130 2'), 'missing new size request')
        image(130, '2') pass(1.2)
        image() pass(0.2)
        assert(step() == 10 and live.screen_logo.image.of == 2, 'late bitmap replaced current image')
        """));

    [Fact]
    public void ExplicitSubtitlePositionsCanDisagreeWithTheirAnchors() => Assert.Equal("passed", Logo("""
        started() logo({corner='top_left'}) image() pass(1.2)
        assert(step() == 10)
        subs['sub-text'], subs['sub-text/ass'] = 'Sign', '{\\an1\\pos(50,80)}Sign'
        pass(0.5)
        assert(not bitmaps[23], 'covered a positioned top sign')
        subs['sub-text/ass'] = '{\\an1\\move(50,80,200,90)}Sign'
        pass(2.5)
        assert(not bitmaps[23], 'covered a moving top sign')
        """));

    [Fact]
    public void ItFollowsThePictureTheScreenAndTheChannelList() => Assert.Equal("passed", Logo("""
        started() logo() image() pass(1.2)
        -- A narrower picture: the bitmap there is is scaled while the new size is made.
        margins.l, margins.r = 360, 360
        sent = {} pass(0.1)
        assert(has(table.concat(sent, '|'), 'silo-live-logo-box 65'), 'the smaller size was not asked for')
        assert(bitmaps[23].dw == 67 and bitmaps[23].dh == 35, 'it was not scaled meanwhile: ' .. bitmaps[23].dw)
        -- The player's corners, pillarbox or not.
        logo({anchor='screen'}) pass(0.1)
        assert(bitmaps[23].x == 1250 and bitmaps[23].y == 774, 'not the player corners: ' .. bitmaps[23].x .. ',' .. bitmaps[23].y)
        -- A picture cropped to fill has the window's corners.
        margins.l, margins.r, margins.t, margins.b = -200, -200, 0, 0
        logo() pass(0.1)
        assert(bitmaps[23].x == 1250 and bitmaps[23].y == 774, 'not the window corners when filled')
        -- Beside the channel list, what the picture has of the window.
        margins.l, margins.r = 0, 0
        logo({anchor='screen'}) handlers['osc-live-browsing']('true', '0.5', '0') pass(0.3)
        assert(bitmaps[23] and bitmaps[23].x + bitmaps[23].dw <= 722, 'it stands under the list')
        handlers['osc-live-browsing']('false')
        -- Without a shape for the picture nothing is placed in it.
        margins.aspect = 0
        logo() pass(0.3)
        assert(not bitmaps[23], 'placed in an unknown picture')
        """));

    [Fact]
    public void ItsSmallMovesTakeASecondAndAnotherChannelStartsClean() => Assert.Equal("passed", Logo("""
        started() logo() image() pass(1.2)
        local x = bitmaps[23].x
        logo({shift_x=1}) pass(0.1)
        assert(bitmaps[23].x > x - 1 and bitmaps[23].x < x + 3, 'it jumped')
        pass(1)
        -- 0.2 % of 1440.
        assert(bitmaps[23].x == x + 3, 'it did not move: ' .. (bitmaps[23].x - x))
        -- Another image's bitmap is not this channel's.
        logo({serial=2}) pass(0.2)
        assert(not bitmaps[23], 'the image before is drawn')
        image(130, '2') pass(1.2)
        assert(step() == 10)
        handlers['osc-live-clear']()
        assert(not bitmaps[23] and not s.live_tv.screen_logo.data, 'it outlived the channel')
        """));
}
