namespace SiloPlayer.Tests;

public sealed partial class MpvOscRuntimeTests
{
    [Theory]
    [InlineData("intro", "ask", "Skip Intro")]
    [InlineData("recap", "never", "Skip Recap")]
    [InlineData("credits", "always", "Skip Credits")]
    public void MarkerOfferExpiresAfterTenSecondsAndTimedEscapeResolvesTheRange(string kind, string mode, string label)
    {
        VerifySkipPills($$"""
            local s = osc_test_state
            handlers['osc-set-markers']('{"content_id":"episode","file_id":1,"{{kind}}_start":60,"{{kind}}_end":95}')
            s.intro_mode, s.duration, s.next_ep_available, s.visible = '{{mode}}', 100, true, false
            s.time_pos = 62
            stopped = true; osc_test_check()
            clock = 104; osc_test_check()
            assert(s.skip_timed and s.skip_label == '{{label}}' and s.skip_progress == 0, 'An initially paused offer must start full')
            stopped = false; osc_test_check()
            clock = 113.9; osc_test_check()
            assert(s.skip_timed and s.skip_progress > .98 and s.skip_fill_pixels > 0, 'Countdown expired before ten seconds')
            clock = 114; osc_test_check()
            assert(not s.skip_visible, 'Timed offer outlived its deadline')
            s.visible = true; osc_test_check()
            assert(s.skip_visible and not s.skip_timed and s.skip_fill_pixels == 0, 'Controls did not return an untimed offer')
            keys['silo-play-pause-space']()
            assert(sent[#sent][1] == 'silo-pause-toggle', 'An untimed pill claimed Space')
            s.time_pos = 59; osc_test_check()
            s.time_pos = 62; osc_test_check()
            assert(s.skip_timed and s.skip_progress == 0, 'Seeking back did not restart the countdown')
            keys['silo-menu-escape']()
            assert(not s.skip_visible and sent[#sent][1] == 'silo-pause-toggle', 'Timed Escape was not consumed')
            s.time_pos = 59; osc_test_check()
            s.time_pos = 62; osc_test_check()
            assert(not s.skip_visible, 'A dismissed timed pill came back')
            handlers['osc-set-markers']('{"content_id":"episode","file_id":1,"load_generation":2,"{{kind}}_start":60,"{{kind}}_end":95}')
            osc_test_check()
            assert(not s.skip_visible, 'A transport reload lost marker resolution')
            handlers['osc-set-markers']('{"content_id":"episode","file_id":1,"reset_auto_skip":true,"{{kind}}_start":60,"{{kind}}_end":95}')
            osc_test_check()
            assert(s.skip_timed, 'A new playback retained marker resolution')
            """);
    }

    [Fact]
    public void SkipOfferCountsShortRebuffersButRestoresThePauseEdgeForASustainedPause()
    {
        VerifySkipPills("""
            local s = osc_test_state
            s.recap_start, s.recap_end, s.time_pos = 0, 60, 2
            osc_test_check()
            clock = 102; cache_paused = true; osc_test_check()
            clock = 103; cache_paused = false; osc_test_check()
            assert(math.abs(s.skip_progress - .3) < .001, 'A brief rebuffer shifted the deadline')
            clock = 109.5; stopped = true; osc_test_check()
            clock = 110.5; osc_test_check()
            assert(s.skip_timed, 'A prompt expired before playback resumed or the pause settled')
            clock = 111; osc_test_check()
            assert(math.abs(s.skip_progress - .95) < .001, 'A sustained pause lost some of the remaining time')
            clock = 120; osc_test_check()
            assert(math.abs(s.skip_progress - .95) < .001, 'The fill moved during a sustained pause')
            stopped = false; osc_test_check()
            clock = 120.49; osc_test_check()
            assert(s.skip_timed, 'The countdown expired immediately on resume')
            clock = 120.5; osc_test_check()
            assert(not s.skip_visible, 'The countdown failed to resume')
            """);
    }

    [Fact]
    public void OverlappingIntroAndNextUpCoverTheSegmentClockWithoutRenewingIt()
    {
        VerifySkipPills("""
            local s = osc_test_state
            s.intro_start, s.intro_end, s.recap_start, s.recap_end = 0, 50, 10, 60
            s.intro_mode, s.time_pos = 'ask', 12
            osc_test_check()
            assert(s.skip_label == 'Skip Intro')
            clock = 110; osc_test_check()
            assert(s.skip_label == 'Skip Recap' and s.skip_progress == 0, 'Recap ran before it showed')
            clock = 112; s.visible = true; osc_test_check()
            assert(s.skip_label == 'Skip Intro' and not s.skip_timed, 'The controls did not restore the expired intro')
            clock = 125; s.visible = false; osc_test_check()
            assert(s.skip_label == 'Skip Recap' and math.abs(s.skip_progress - .2) < .001, 'Intro cover consumed the recap timer')
            handlers['osc-set-post-roll']('true')
            assert(not s.skip_visible, 'Next Up did not cover the pill immediately')
            clock = 150; handlers['osc-set-post-roll']('false'); osc_test_check()
            assert(s.skip_label == 'Skip Recap' and math.abs(s.skip_progress - .2) < .001, 'Next Up consumed the recap timer')
            clock = 158; osc_test_check()
            assert(not s.skip_visible, 'The covered timer renewed')
            s.visible = true; osc_test_check()
            keys['silo-menu-escape'](); osc_test_check()
            assert(s.skip_label == 'Skip Recap' and s.skip_visible and not s.skip_timed, 'An expired recap returned timed')
            """);
    }

    [Theory]
    [InlineData("silo-play-pause-space")]
    [InlineData("silo-menu-activate")]
    [InlineData("osc-controller-activate")]
    public void RootActivationSkipsOnlyWhenTheTimedPillOwnsTheInput(string binding)
    {
        VerifySkipPills($$"""
            local s = osc_test_state
            local activate = keys['{{binding}}'] or handlers['{{binding}}']
            s.recap_start, s.recap_end, s.time_pos = 0, 40, 5
            osc_test_check()
            s.controller_focus_name = 'btn_play'
            activate()
            assert(sent[#sent][1] == 'silo-pause-toggle', 'The pill stole activation from the transport')
            s.controller_focus_name = nil
            s.native_menu_request = { owner='test', sequence=1 }
            activate()
            for _, msg in ipairs(sent) do assert(msg[1] ~= 'silo-seek-absolute', 'The pill stole activation from a menu') end
            s.native_menu_request = nil
            activate()
            local msg = sent[#sent]
            assert(msg[1] == 'silo-seek-absolute' and msg[2] == '40' and msg[4] == 'skip_recap', 'Root activation did not skip')
            assert(s.skip_visible, 'An unconfirmed seek retired the pill')
            s.time_pos = 40; osc_test_check()
            s.time_pos = 5; osc_test_check()
            assert(not s.skip_visible, 'The confirmed marker seek did not resolve the pill')
            """);
    }

    [Theory]
    [InlineData("recap")]
    [InlineData("credits")]
    public void AutomaticSegmentSkipResolvesOnlyAfterASeekLands(string kind)
    {
        VerifySkipPills($$"""
            local s = osc_test_state
            s.duration, s.time_pos = 100, 70
            handlers['osc-set-markers']('{"content_id":"episode","file_id":42,"{{kind}}_start":60,"{{kind}}_end":95}')
            s['auto_skip_{{kind}}'] = true
            osc_test_check()
            local pending = assert(s.marker_prompts.pending)
            assert(pending.automatic and sent[#sent][4] == 'automatic')
            clock = 103; s.time_pos = 73; osc_test_check()
            clock = 106; s.time_pos = 76; osc_test_check()
            assert(s.skip_visible and s.skip_timed, 'Refused automatic skip hid its marker permanently')
            assert(not s.marker_prompts.resolved[pending.prompt.key], 'Uninterrupted playback confirmed an automatic skip')
            handlers['osc-set-markers']('{"content_id":"episode","file_id":42,"reset_auto_skip":true,"{{kind}}_start":60,"{{kind}}_end":95}')
            osc_test_check()
            s.time_pos = 95; osc_test_check()
            s.time_pos = 70; osc_test_check()
            assert(not s.skip_visible and not s.marker_prompts.undo, 'A confirmed automatic skip was offered again')
            """);
    }

    private static void VerifySkipPills(string scenario)
    {
        var result = CaptureStats(1920, 1080, 1920, 1080, false, setup: $$"""
            osc_test_state.visible = false
            local clock, stopped, cache_paused = 100, false, false
            mp.get_time = function() return clock end
            local native = mp.get_property_native
            mp.get_property_native = function(name, fallback)
                if name == 'pause' then return stopped end
                if name == 'paused-for-cache' then return cache_paused end
                return native(name, fallback)
            end
            {{scenario}}
            mp.set_property('user-data/skip-test', 'passed')
            """, rawAss: true, resultProperty: "user-data/skip-test", beforeScript: """
            handlers, keys, sent = {}, {}, {}
            local register = mp.register_script_message
            mp.register_script_message = function(name, fn) handlers[name] = fn; return register(name, fn) end
            local add = mp.add_forced_key_binding
            mp.add_forced_key_binding = function(key, name, fn, flags) keys[name] = fn; return add(key, name, fn, flags) end
            local command = mp.commandv
            mp.commandv = function(...)
                local args = {...}
                if args[1] == 'script-message' and args[2]:sub(1, 5) == 'silo-' then
                    table.insert(sent, {unpack(args, 2)})
                    return
                end
                return command(...)
            end
            """);
        Assert.Equal("passed", result);
    }
}
