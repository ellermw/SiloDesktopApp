using System.Text.Json;
using SiloPlayer.Player;

internal static partial class PlaybackHudCompletionNativeFixture
{
    private static async Task LoadProductionOsc(MpvPlayer mpv)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Message(string[] args) { if (args.Length > 0 && args[0] == "silo-completion-ready") ready.TrySetResult(); }
        mpv.ScriptMessageReceived += Message;
        try
        {
            var path = Path.Combine(Program.ResultDirectory, "completion-observer.lua");
            await File.WriteAllTextAsync(path, await File.ReadAllTextAsync(Path.Combine(Program.AppDirectory, "libs/mpv/scripts/silo-osc.lua")) + """

                mp.register_script_message('completion-sample-pill', function()
                    local duration, pos, available = state.duration, state.time_pos, state.next_ep_available
                    state.duration, state.time_pos, state.next_ep_available = 100, 99, true
                    check_next_episode_button()
                    state.completion_sampled_pill = state.next_ep_visible
                    state.duration, state.time_pos, state.next_ep_available = duration, pos, available
                    check_next_episode_button()
                end)
                mp.register_script_message('completion-manual-next', function() request_next_episode('viewer') end)
                mp.register_script_message('completion-query', function(id)
                    mp.commandv('script-message','silo-completion-query',id,require('mp.utils').format_json({
                        sampled_pill=state.completion_sampled_pill,
                        cover=state.loading_backdrop_shown~=nil, disabled=state.osc_disabled, next_title=state.next_ep_detail and state.next_ep_detail.title or "",
                        content=state.marker_content_id or '', load=state.marker_load_generation or 0, play=state.marker_play_generation or 0,
                        still=state.next_ep_still_shown~=nil, countdown=state.next_ep_countdown_active,
                        autoplay=state.auto_play_next==nil and 'unknown' or tostring(state.auto_play_next),
                        auto_skip_credits=state.auto_skip_credits, intro_mode=state.intro_mode,
                        skip_label=state.skip_visible and state.skip_label or '',
                        credits_details=state.marker_details and state.marker_details.credits or '',
                        forward=state.video_skip_forward or 0,
                        text=(state.playback_wait_overlay and state.playback_wait_overlay.data or ''):gsub('{[^}]*}','')}))
                end)
                -- Put the production script inside a credits marker and let its real tick run.
                -- silo-server #4502: the script starts no Up next card and sends no automatic
                -- advance from the credits marker; Next Up is the host's post-roll screen.
                mp.register_script_message('completion-expire-credits',function()
                    state.osc_disabled,state.post_roll_active=false,false
                    state.duration,state.time_pos,state.credits_start,state.credits_end=100,91,90,99
                    state.next_ep_available,state.next_ep_countdown_cancelled=true,false
                    state.next_ep_countdown_active=false
                    tick()
                end)
                mp.commandv('script-message','silo-completion-ready')
                """);
            Check(typeof(MpvPlayer).GetMethod("Command", Flags)!.Invoke(mpv, [(object)new[] { "load-script", path }]) is true,
                "Published production OSC could not load in the actual service player.");
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { mpv.ScriptMessageReceived -= Message; }
    }

    private static async Task<JsonElement> QueryOsc(MpvPlayer mpv)
    {
        var id = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Message(string[] args)
        {
            if (args.Length == 3 && args[0] == "silo-completion-query" && args[1] == id)
                reply.TrySetResult(JsonDocument.Parse(args[2]).RootElement.Clone());
        }
        mpv.ScriptMessageReceived += Message;
        try { mpv.SendScriptMessage("completion-query", id); return await reply.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
        finally { mpv.ScriptMessageReceived -= Message; }
    }

    private static async Task WaitForOscOwner(SiloPlayer.Services.PlayerService service)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until)
        {
            var data = await QueryOsc(service.Mpv!);
            if (data.GetProperty("content").GetString() == service.ContentId &&
                data.GetProperty("load").GetInt64() == (long)Field(service, "_fileLoadGeneration")! &&
                data.GetProperty("play").GetInt64() == (long)Field(service, "_playRequestGeneration")!) return;
            await Task.Delay(25);
        }
        throw new InvalidOperationException("Production OSC owner publication did not settle before accelerating the fixture clock.");
    }
}
