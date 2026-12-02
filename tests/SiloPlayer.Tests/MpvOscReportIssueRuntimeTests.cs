namespace SiloPlayer.Tests;

/// <summary>
/// "Report an issue", the last item of the player's More menu (official #5579, PlayerControlsParts.tsx MoreMenuItems at
/// bc17dc056), in the Lua controls: the native More menu's "report" choice and the Lua-drawn compact overflow both reach
/// the host's <c>silo-report-problem</c>, only while the host offers it (<c>osc-set-report-available</c>).
/// </summary>
public sealed partial class MpvOscRuntimeTests
{
    private const string ReportProbe = """
        report_handlers, report_requests, report_intents = {}, {}, {}
        local register = mp.register_script_message
        mp.register_script_message = function(name, callback)
            report_handlers[name] = callback
            return register(name, callback)
        end
        local command = mp.commandv
        mp.commandv = function(...)
            local args = {...}
            if args[1] == 'script-message' and args[2]:match('^silo%-native%-.+%-open$') then
                table.insert(report_requests, args); return
            end
            if args[1] == 'script-message' and (args[2] == 'silo-report-problem' or args[2] == 'silo-pip-toggle') then
                table.insert(report_intents, args[2]); return
            end
            return command(...)
        end
        """;

    [Theory]
    [InlineData("true", "silo-report-problem")]
    [InlineData("false", "")]
    public void NativeMoreReportChoiceReachesTheHostOnlyWhileOffered(string available, string intents)
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: $$"""
            local s = osc_test_state
            s.osc_disabled, s.playback_loading = false, false
            s.visible, s.current_alpha, s.target_alpha = true, 1, 1
            report_handlers['osc-set-report-available']('{{available}}')
            report_handlers['osc-native-more-scope']('11111111111111111111111111111111')
            osc_test_layout(); s.controller_focus_name = 'btn_more'; osc_test_activate()
            local request = assert(report_requests[1])
            assert(request[2] == 'silo-native-more-open')
            report_handlers['osc-native-menu-closed'](request[3], request[4], 'true')
            report_handlers['osc-native-more-action'](request[3], request[4], 'report')
            -- A second delivery of the same one-use choice is ignored.
            report_handlers['osc-native-more-action'](request[3], request[4], 'report')
            mp.set_property('user-data/report-result', table.concat(report_intents, ','))
            """, rawAss: true, resultProperty: "user-data/report-result", beforeScript: ReportProbe,
            windowWidth: 1280, windowHeight: 720);
        Assert.Equal(intents, output);
    }

    [Theory]
    [InlineData("pointer")]
    [InlineData("controller")]
    public void CompactLegacyOverflowListsReportAnIssueLastAndSendsIt(string route)
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: $$"""
            local s = osc_test_state
            s.osc_disabled, s.pause, s.playback_loading, s.post_roll_active = false, false, false, false
            s.visible, s.current_alpha, s.target_alpha = true, 1, 1
            report_handlers['osc-set-report-available']('true')
            osc_test_layout()
            s.controller_focus_name = 'btn_more'; osc_test_activate(); osc_test_tick()
            assert(s.compact_menu_visible and #report_requests == 0, 'the legacy overflow did not open')
            local names = {}
            for _, item in ipairs(s.compact_menu_items) do table.insert(names, item.name) end
            local row = s.compact_menu_items[#s.compact_menu_items]
            assert(row.name == 'btn_report' and not row.disabled, 'Report an issue is not the last row: ' .. table.concat(names, ','))
            if '{{route}}' == 'pointer' then
                report_handlers['osc-mouse-down'](tostring(row.x + row.w / 2), tostring(row.y + row.h / 2))
            else
                s.controller_focus_name = 'overflow_btn_report'; osc_test_activate()
            end
            osc_test_tick()
            mp.set_property('user-data/report-result', table.concat(report_intents, ',') .. ':' .. tostring(s.compact_menu_visible))
            """, rawAss: true, resultProperty: "user-data/report-result", beforeScript: ReportProbe,
            windowWidth: 480, windowHeight: 480);
        Assert.Equal("silo-report-problem:false", output);
    }

    [Fact]
    public void CompactLegacyOverflowLeavesReportAnIssueOutWhenNotOffered()
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: """
            local s = osc_test_state
            s.osc_disabled, s.pause, s.playback_loading, s.post_roll_active = false, false, false, false
            s.visible, s.current_alpha, s.target_alpha = true, 1, 1
            report_handlers['osc-set-report-available']('true')
            report_handlers['osc-set-report-available']('false')
            osc_test_layout()
            s.controller_focus_name = 'btn_more'; osc_test_activate(); osc_test_tick()
            local names = {}
            for _, item in ipairs(s.compact_menu_items) do table.insert(names, item.name) end
            -- A queued controller activation of the withdrawn row does nothing.
            s.controller_focus_name = 'overflow_btn_report'; osc_test_activate(); osc_test_tick()
            mp.set_property('user-data/report-result', table.concat(names, ',') .. ':' .. #report_intents)
            """, rawAss: true, resultProperty: "user-data/report-result", beforeScript: ReportProbe,
            windowWidth: 480, windowHeight: 480);
        Assert.DoesNotContain("btn_report", output);
        Assert.EndsWith(":0", output);
        Assert.StartsWith("btn_", output);
    }
}
