namespace SiloPlayer.Tests;

public sealed partial class MpvOscRuntimeTests
{
    [Theory]
    [InlineData("intro", "ask", "Skip Intro")]
    [InlineData("recap", "never", "Skip Recap")]
    [InlineData("credits", "always", "Skip Credits")]
    [InlineData("preview", "never", "Skip Preview")]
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
    public void PreviewWaitsBehindRecapAndCreditsAndKeepsItsClockAcrossMarkerRefreshes()
    {
        VerifySkipPills("""
            local s = osc_test_state
            local utils = require('mp.utils')
            local data = { content_id='episode', file_id=1, recap_start=20, recap_end=45,
                credits_start=30, credits_end=70 }
            local function publish() handlers['osc-set-markers'](utils.format_json(data)) end
            s.duration, s.time_pos = 100, 8
            osc_test_check()
            assert(not s.skip_visible, 'A title without a preview marker offered a skip')
            data.preview_end = 85; publish(); osc_test_check()
            assert(not s.skip_visible, 'An incomplete marker was treated as a preview starting at zero')
            data.marker_segments = {{kind='preview', start_seconds=5, end_seconds=85}}
            publish(); osc_test_check()
            assert(s.skip_timed and s.skip_label == 'Skip Preview' and s.skip_target == 85)
            clock = 102; s.time_pos = 35; osc_test_check()
            assert(s.skip_label == 'Skip Recap', 'Preview or credits took priority over recap')
            clock = 104; s.time_pos = 45; osc_test_check()
            assert(s.skip_label == 'Skip Credits', 'Preview took priority over credits')
            data.load_generation, data.intro_end = 2, 3
            clock = 110; publish(); osc_test_check()
            clock = 120; s.time_pos = 70; osc_test_check()
            assert(s.skip_label == 'Skip Preview' and math.abs(s.skip_progress - .2) < .001, 'Covered preview lost its remaining time')
            keys['silo-menu-activate']()
            assert(sent[#sent][1] == 'silo-seek-absolute' and sent[#sent][2] == '85' and sent[#sent][4] == 'viewer')
            data.recap_end = 46; publish(); osc_test_check()
            assert(s.marker_prompts.pending and s.skip_visible, 'Marker refresh discarded a pending preview seek')
            s.time_pos = 85; osc_test_check()
            s.time_pos = 74; osc_test_check()
            assert(not s.skip_visible, 'A confirmed preview skip came back')
            """);
    }

    [Fact]
    public void PreviewTakesTheCompactNextEpisodeSlotUntilItsEnd()
    {
        VerifySkipPills("""
            local s = osc_test_state
            s.duration, s.next_ep_available, s.visible = 1200, true, true
            s.credits_start, s.credits_end = 1100, 1150
            s.preview_start, s.preview_end = 1150, 1180
            s.time_pos = 1150; osc_test_check()
            assert(s.skip_timed and s.skip_label == 'Skip Preview' and not s.next_ep_visible)
            handlers['osc-set-post-roll']('true'); osc_test_check()
            assert(not s.skip_visible, 'Preview covered host post-roll')
            handlers['osc-set-post-roll']('false'); osc_test_check()
            assert(s.skip_timed and not s.next_ep_visible)
            keys['silo-play-pause-space']()
            assert(sent[#sent][1] == 'silo-seek-absolute' and tonumber(sent[#sent][2]) == 1180)
            s.time_pos = 1180; osc_test_check()
            assert(not s.skip_visible and s.next_ep_visible, 'Next Episode did not return after the preview')
            """);
    }

    [Fact]
    public void InvalidPreviewCannotHideALaterOverlappingOccurrence()
    {
        VerifySkipPills("""
            local s = osc_test_state
            handlers['osc-set-markers']([[{"marker_segments":[
                {"kind":"preview","start_seconds":-1,"end_seconds":30},
                {"kind":"preview","start_seconds":5,"end_seconds":20}]}]])
            s.time_pos = 10; osc_test_check()
            assert(s.skip_timed and s.skip_label == 'Skip Preview' and s.skip_target == 20)
            s.time_pos = 20; osc_test_check()
            assert(not s.skip_visible, 'Invalid preview survived the valid occurrence')
            """);
    }

    [Fact]
    public void PreviewWaitsForAutomaticIntroLandingAndUndoExpiry()
    {
        VerifySkipPills("""
            local s = osc_test_state
            s.intro_mode, s.intro_start, s.intro_end = 'always', 0, 20
            s.preview_start, s.preview_end, s.time_pos = 0, 40, 5
            osc_test_check()
            local pending = assert(s.marker_prompts.pending)
            assert(pending.automatic and pending.prompt.kind == 'intro' and not s.skip_visible)
            keys['silo-play-pause-space']()
            assert(sent[#sent][1] == 'silo-pause-toggle' and s.marker_prompts.pending == pending)
            s.request_marker_skip(s.marker_prompts.offers.preview, false)
            assert(s.marker_prompts.pending == pending, 'A stale preview request replaced the intro seek')
            clock = 101; s.time_pos = 20; osc_test_check()
            assert(s.marker_prompts.resolved[pending.prompt.key] and s.skip_timed and s.skip_label == 'Watch Intro')
            clock = 111; s.time_pos = 30; osc_test_check()
            assert(not s.marker_prompts.undo and s.skip_timed and s.skip_label == 'Skip Preview' and s.skip_progress == 0)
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
    [InlineData("silo-play-pause-space", "recap", "skip_recap")]
    [InlineData("silo-menu-activate", "recap", "skip_recap")]
    [InlineData("osc-controller-activate", "recap", "skip_recap")]
    [InlineData("silo-play-pause-space", "preview", "viewer")]
    [InlineData("silo-menu-activate", "preview", "viewer")]
    [InlineData("osc-controller-activate", "preview", "viewer")]
    public void RootActivationSkipsOnlyWhenTheTimedPillOwnsTheInput(string binding, string kind, string intent)
    {
        VerifySkipPills($$"""
            local s = osc_test_state
            local activate = keys['{{binding}}'] or handlers['{{binding}}']
            s['{{kind}}_start'], s['{{kind}}_end'], s.time_pos = 0, 40, 5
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
            assert(msg[1] == 'silo-seek-absolute' and msg[2] == '40' and msg[4] == '{{intent}}', 'Root activation did not skip')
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

    [Fact]
    public void IntroSkipWaitsForTheReplacementTimelineAndSurvivesPreferenceRefresh()
    {
        VerifySkipPills("""
            local s = osc_test_state
            local prompts = s.marker_prompts
            handlers['osc-set-markers']('{"content_id":"episode","file_id":42,"intro_start":60,"intro_end":95}')
            handlers['osc-set-intro-mode']('always')
            handlers['osc-set-timeline']('0', '200', 'false')
            properties['time-pos']('time-pos', 60); osc_test_check()
            local pending = assert(prompts.pending)
            handlers['osc-set-transport-reloading']('true')
            clock = 106; osc_test_check()
            assert(prompts.pending == pending, 'Replanning consumed the refusal timeout')
            handlers['osc-set-timeline']('95', '200', 'false'); osc_test_check()
            assert(s.time_pos == 155 and prompts.pending == pending, 'Outgoing raw time cancelled the skip')
            properties['time-pos']('time-pos', nil); osc_test_check()
            assert(prompts.pending == pending and not prompts.undo, 'Missing time-pos confirmed a landing')
            events['file-loaded']()
            handlers['osc-suspend-intro-mode']()
            handlers['osc-set-markers']('{"content_id":"episode","file_id":42,"load_generation":2,"intro_start":60,"intro_end":95,"preview_end":150}')
            handlers['osc-set-transport-reloading']('false'); osc_test_check()
            assert(prompts.pending == pending, 'Spinner retirement substituted for a valid time-pos')
            properties['time-pos']('time-pos', 0); osc_test_check()
            handlers['osc-set-intro-mode']('always', '0', '2'); osc_test_check()
            assert(prompts.resolved[pending.prompt.key] and not prompts.pending, 'Replacement landing was not confirmed')
            assert(s.skip_timed and s.skip_label == 'Watch Intro' and s.skip_target == 60)
            clock = 109; handlers['osc-suspend-intro-mode'](); osc_test_check()
            handlers['osc-set-markers']('{"content_id":"episode","file_id":42,"intro_start":60,"intro_end":95,"preview_end":155}')
            clock = 120; handlers['osc-set-intro-mode']('always'); osc_test_check()
            assert(s.skip_offer == prompts.undo and math.abs(s.skip_progress - .3) < .001, 'Undo clock did not survive refresh')
            clock = 127; osc_test_check()
            assert(not prompts.undo and not s.skip_visible, 'Watch Intro exceeded ten seconds')
            """);
    }

    [Fact]
    public void RefusedReplanResumesTheRemainingSkipTimeout()
    {
        VerifySkipPills("""
            local s = osc_test_state
            s.intro_mode, s.intro_start, s.intro_end, s.time_pos = 'always', 60, 95, 70
            osc_test_check()
            clock = 102; handlers['osc-set-transport-reloading']('true')
            clock = 110; handlers['osc-set-transport-reloading']('false'); osc_test_check()
            assert(s.marker_prompts.pending and not s.skip_visible)
            clock = 113; osc_test_check()
            assert(not s.marker_prompts.pending and s.skip_timed and s.skip_label == 'Skip Intro')
            """);
    }

    [Fact]
    public void SameFileReloadDoesNotRearmAnExpiredAskOffer()
    {
        VerifySkipPills("""
            local s = osc_test_state
            handlers['osc-set-intro-mode']('ask')
            s.intro_start, s.intro_end, s.time_pos = 60, 95, 65
            osc_test_check()
            clock = 110; s.visible = true; osc_test_check()
            local expired = assert(s.skip_offer)
            assert(not s.skip_timed)
            handlers['osc-set-transport-reloading']('true')
            s.time_pos = 0; osc_test_check()
            handlers['osc-suspend-intro-mode']()
            s.time_pos = 65; handlers['osc-set-transport-reloading']('false'); osc_test_check()
            handlers['osc-set-intro-mode']('ask'); osc_test_check()
            assert(s.skip_offer == expired and not s.skip_timed, 'Reload renewed the expired intro')
            keys['silo-play-pause-space']()
            assert(sent[#sent][1] == 'silo-pause-toggle')
            """);
    }

    [Theory]
    [InlineData(80, 76)]
    [InlineData(62, 57)]
    public void AutomaticIntroWaitsForItsOwnLandingAfterTheScrubKeyframe(int origin, int keyframe)
    {
        VerifySkipPills($$"""
            local s = osc_test_state
            s.intro_mode, s.intro_start, s.intro_end, s.time_pos = 'always', 60, 95, {{origin}}
            osc_test_check()
            local pending = assert(s.marker_prompts.pending)
            s.time_pos = {{keyframe}}; osc_test_check()
            assert(s.marker_prompts.pending == pending and not s.skip_visible)
            s.time_pos = 95; osc_test_check()
            assert(s.marker_prompts.resolved[pending.prompt.key] and not s.marker_prompts.pending)
            assert(s.skip_timed and s.skip_label == 'Watch Intro' and s.skip_target == 60)
            """);
    }

    [Fact]
    public void PlaybackUpdateBeforeSeekEventIsNotTheIntroLanding()
    {
        VerifySkipPills("""
            local s = osc_test_state
            s.intro_mode, s.intro_start, s.intro_end = 'always', 60, 95
            handlers['osc-set-timeline']('0', '200', 'true')
            properties['time-pos']('time-pos', 60); osc_test_check()
            local pending = assert(s.marker_prompts.pending)
            clock = 100.04; properties['time-pos']('time-pos', 60.04)
            events.seek(); osc_test_check()
            assert(s.marker_prompts.pending == pending and pending.seek and not s.skip_visible)
            properties['time-pos']('time-pos', 95); osc_test_check()
            assert(s.marker_prompts.resolved[pending.prompt.key] and not s.marker_prompts.pending)
            assert(s.skip_timed and s.skip_label == 'Watch Intro' and s.skip_target == 60)
            """);
    }

    [Theory]
    [InlineData(95)]
    [InlineData(105)]
    public void EarlyIntroKeyframeNeedsTheMatchingTrackedSeek(int markerEnd)
    {
        VerifySkipPills($$"""
            local s = osc_test_state
            s.duration, s.time_pos = 100, 60
            s.intro_mode, s.intro_start, s.intro_end = 'always', 60, {{markerEnd}}
            osc_test_check()
            local pending = assert(s.marker_prompts.pending)
            local target = sent[#sent][2]
            assert(tonumber(target) == {{markerEnd}})
            events.seek(); s.time_pos = 90; osc_test_check()
            handlers['osc-marker-seek-landed']('90', '90'); osc_test_check()
            assert(s.marker_prompts.pending == pending and not pending.seek and not s.skip_visible)
            assert(not s.marker_prompts.resolved[pending.prompt.key])
            handlers['osc-marker-seek-landed'](target, '90'); osc_test_check()
            assert(s.marker_prompts.resolved[pending.prompt.key] and not s.marker_prompts.pending)
            assert(s.skip_timed and s.skip_label == 'Watch Intro' and s.skip_target == 60)
            clock = 110; s.time_pos = 100; osc_test_check()
            assert(not s.skip_visible and not s.marker_prompts.undo)
            """);
    }

    [Fact]
    public void UnrelatedSeekCannotConfirmARefusedSkipThroughNormalPlayback()
    {
        VerifySkipPills("""
            local s = osc_test_state
            s.duration, s.time_pos = 100, 90
            s.credits_start, s.credits_end, s.auto_skip_credits = 90, 95, true
            osc_test_check()
            local key = assert(s.marker_prompts.pending).prompt.key
            events.seek(); osc_test_check()
            clock = 101; s.time_pos = 91; osc_test_check()
            clock = 102.6; s.time_pos = 92.6; osc_test_check()
            assert(not s.marker_prompts.resolved[key], 'Normal playback counted as the requested seek')
            assert(s.skip_timed and s.skip_label == 'Skip Credits', 'Unrelated seek suppressed manual fallback')
            """);
    }

    [Fact]
    public void MarkerEditsRetainOnlyTheUnchangedRanges()
    {
        VerifySkipPills("""
            local s = osc_test_state
            local utils = require('mp.utils')
            local data = {content_id='episode', file_id=42, marker_segments={
                {kind='recap', start_seconds=0, end_seconds=60},
                {kind='recap', start_seconds=70, end_seconds=80}}}
            local function publish() handlers['osc-set-markers'](utils.format_json(data)) end
            s.time_pos = 2; publish(); osc_test_check()
            clock = 108; data.preview_start, data.preview_end = 100, 120; publish(); osc_test_check()
            assert(math.abs(s.skip_progress - .8) < .001, 'A preview edit renewed the recap')
            data.marker_segments[2].end_seconds = 85; publish(); osc_test_check()
            assert(math.abs(s.skip_progress - .8) < .001, 'Editing a different recap renewed the active range')
            clock = 110; osc_test_check()
            assert(not s.skip_visible, 'Unchanged recap outlived its original deadline')
            data.marker_segments[1].end_seconds = 55; publish(); osc_test_check()
            assert(s.skip_timed and s.skip_target == 55 and s.skip_progress == 0, 'Changed recap kept the old clock')
            """);
    }

    [Fact]
    public void NextEpisodeIsClickableWherePaintedAsCreditsEnd()
    {
        VerifySkipPills("""
            local s = osc_test_state
            s.duration, s.time_pos, s.next_ep_available = 100, 95.9, true
            s.credits_start, s.credits_end = 90, 96
            osc_test_check()
            assert(s.skip_visible and not s.next_ep_visible)
            s.time_pos = 96; osc_test_check()
            local painted = assert(s.next_ep_rect)
            assert(not s.skip_visible and s.next_ep_overlay.data:find('Next episode', 1, true))
            s.mouse_x, s.mouse_y = painted.x + painted.w / 2, painted.y + painted.h / 2
            osc_test_mouse_down()
            assert(sent[#sent][1] == 'silo-next-episode' and not s.next_ep_visible, 'Painted bounds missed the click')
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
            events, properties = {}, {}
            local event, observe = mp.register_event, mp.observe_property
            mp.register_event = function(name, fn) events[name] = fn; return event(name, fn) end
            mp.observe_property = function(name, kind, fn) properties[name] = fn; return observe(name, kind, fn) end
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
