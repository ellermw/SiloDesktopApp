namespace SiloPlayer.Tests;

// Direct connections in the real OSC: the stats overlay's "Connection" row and
// the "Switch to Automatic" action of a direct_only failure card.
public sealed partial class MpvOscRuntimeTests
{
    private const string DirectConnectionProbe = """
        handlers, keys, intents = {}, {}, {}
        local register = mp.register_script_message
        mp.register_script_message = function(name, fn) handlers[name] = fn; return register(name, fn) end
        local add = mp.add_forced_key_binding
        mp.add_forced_key_binding = function(key, name, fn, flags) keys[name] = fn; return add(key, name, fn, flags) end
        local command = mp.commandv
        mp.commandv = function(...)
            local args = {...}
            if args[1] == 'script-message' and (args[2] == 'silo-playback-switch-automatic' or args[2] == 'silo-playback-retry'
                or args[2] == 'silo-exit') then
                table.insert(intents, args[2]); return
            end
            return command(...)
        end
        """;

    [Fact]
    public void DirectConnectionStatsRowAppearsOnlyWithAPathAndFollowsItsChanges()
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: """
            local s = osc_test_state
            s.osc_disabled = false
            s.play_method_str, s.protocol_str, s.stream_type_str = 'Transcode', 'https', 'HLS'
            handlers['osc-toggle-stats']()
            local before = s.stats_overlay.data
            local results = {}
            table.insert(results, 'none=' .. tostring(not before:find('Connection', 1, true)))
            handlers['osc-set-connection-path']('Direct')
            local direct = s.stats_overlay.data
            local stream, row, video = direct:find('Stream type', 1, true), direct:find('Connection', 1, true), direct:find('VIDEO INFO', 1, true)
            table.insert(results, 'direct=' .. tostring(row ~= nil and direct:find('Direct', 1, true) ~= nil))
            table.insert(results, 'placed=' .. tostring(stream ~= nil and row ~= nil and video ~= nil and stream < row and row < video))
            handlers['osc-set-connection-path']('Regular')
            local regular = s.stats_overlay.data
            table.insert(results, 'regular=' .. tostring(regular:find('Regular', 1, true) ~= nil and not regular:find('Direct', 1, true)))
            handlers['osc-set-connection-path']('Direct (mapped port)')
            table.insert(results, 'mapped=' .. tostring(s.stats_overlay.data:find('Direct (mapped port)', 1, true) ~= nil))
            handlers['osc-set-connection-path']('')
            table.insert(results, 'cleared=' .. tostring(s.stats_overlay.data == before))
            mp.set_property('user-data/dc-stats', table.concat(results, ','))
            """, rawAss: true, resultProperty: "user-data/dc-stats", beforeScript: DirectConnectionProbe,
            windowWidth: 1920, windowHeight: 1080);
        Assert.Equal("none=true,direct=true,placed=true,regular=true,mapped=true,cleared=true", output);
    }

    [Theory]
    [InlineData(1280, 720, false)]
    [InlineData(480, 360, true)]
    public void DirectConnectionFailureCardOffersSwitchToAutomatic(int width, int height, bool stacked)
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: """
            local s = osc_test_state
            s.osc_disabled = false
            handlers['osc-show-playback-failure']([[{"title":"Direct connection unavailable","message":"This device is set to use only a direct connection to the server.","can_retry":true,"switch_automatic":true}]])
            local names, inside, top, bottom = {}, true, nil, nil
            local W = s.osd_width
            for _, a in ipairs(s.playback_failure_actions) do
                table.insert(names, a.action)
                inside = inside and a.x >= 0 and a.x + a.w <= W
                if a.action == 'switch_automatic' then top = a.y else bottom = a.y end
            end
            local results = { table.concat(names, '|'), s.playback_failure_focus, tostring(inside),
                tostring(top ~= nil and bottom ~= nil and top < bottom) }
            local card = s.playback_failure_rect or {}
            table.insert(results, tostring(card.y ~= nil and card.y >= 0 and card.y + card.h <= s.osd_height and card.x >= 0 and card.x + card.w <= W))
            keys['silo-control-focus-next']()
            table.insert(results, s.playback_failure_focus)
            keys['silo-seek-back']()
            keys['silo-seek-back']()
            table.insert(results, s.playback_failure_focus)
            keys['silo-menu-home']()
            keys['silo-menu-activate']()
            table.insert(results, table.concat(intents, '|'))
            mp.set_property('user-data/dc-failure', table.concat(results, ','))
            """, rawAss: true, resultProperty: "user-data/dc-failure", beforeScript: DirectConnectionProbe,
            windowWidth: width, windowHeight: height);
        Assert.Equal($"switch_automatic|retry|exit,switch_automatic,true,{(stacked ? "true" : "false")},true,retry,exit,silo-playback-switch-automatic", output);
    }

    [Fact]
    public void DirectConnectionFailureCardWithoutTheOfferIsUnchanged()
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: """
            local s = osc_test_state
            s.osc_disabled = false
            handlers['osc-show-playback-failure']([[{"title":"Playback failed","message":"Playback failed.","can_retry":true}]])
            local names = {}
            for _, a in ipairs(s.playback_failure_actions) do table.insert(names, a.action) end
            local results = { table.concat(names, '|'), s.playback_failure_focus }
            keys['silo-control-focus-next']()
            table.insert(results, s.playback_failure_focus)
            keys['silo-seek-back']()
            table.insert(results, s.playback_failure_focus)
            keys['silo-menu-activate']()
            handlers['osc-show-playback-failure']([[{"title":"Playback failed","message":"Playback failed.","can_retry":false,"switch_automatic":true}]])
            names = {}
            for _, a in ipairs(s.playback_failure_actions) do table.insert(names, a.action) end
            table.insert(results, table.concat(names, '|'))
            table.insert(results, table.concat(intents, '|'))
            mp.set_property('user-data/dc-failure-plain', table.concat(results, ','))
            """, rawAss: true, resultProperty: "user-data/dc-failure-plain", beforeScript: DirectConnectionProbe,
            windowWidth: 1280, windowHeight: 720);
        // A switch offer without a retry is not drawn: switching ends in a retry.
        Assert.Equal("retry|exit,retry,exit,retry,exit,silo-playback-retry", output);
    }
}
