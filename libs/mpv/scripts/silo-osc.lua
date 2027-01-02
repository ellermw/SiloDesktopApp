-- Silo Player - Custom OSC (On-Screen Controller)
-- A clean, modern control bar for the Silo media player.
-- Renders via mpv's ASS/OSD overlay system with mouse input handling.

local mp = require 'mp'
local assdraw = require 'mp.assdraw'
local msg = require 'mp.msg'

--------------------------------------------------------------------------------
-- Configuration
--------------------------------------------------------------------------------
local config = {
    hud_height          = 164,       -- 16 top + 44 seek + 12 gap + 60 row + 32 bottom
    gradient_height     = 0,
    bar_padding_x       = 32,
    bar_padding_bottom  = 32,

    -- Colors in ASS BGR hex (no # prefix)
    bar_bg_color        = "1A1A1A",
    accent_color        = "6EB8E8",   -- #E8B86E projector-lamp amber in BGR
    text_color          = "EFF3F5",
    dim_text_color      = "B3BABD",
    seek_bg_color       = "FFFFFF",
    seek_buffered_color = "FFFFFF",
    volume_bg_color     = "555555",

    -- Alpha (hex): 00=opaque, FF=transparent
    bar_bg_alpha        = "2E",       -- WebUI bottom stop: rgb(0 0 0 / 0.82)
    button_alpha        = "00",
    text_alpha          = "00",
    dim_text_alpha      = "44",

    -- Seek bar
    seek_height         = 6,
    seek_hover_height   = 9,
    seek_thumb_radius   = 8,

    -- Volume
    volume_bar_width    = 96,
    volume_bar_height   = 4,
    volume_thumb_radius = 6,

    -- Timing
    hide_timeout        = 3.0,
    fade_duration       = 0.30,

    -- Stats overlay
    stats_padding       = 14,
    stats_line_height   = 22,
    stats_font_size     = 16,
    stats_bg_alpha      = "B0",

    -- Bottom-left media identity. These are CSS-pixel equivalents at 1080p;
    -- metadata_scale() enlarges them more assertively on true 4K surfaces.
    font_size_title     = 18,
    font_size_subtitle  = 13,
    font_size_time      = 13,

    -- Button dimensions
    button_size         = 60,
    small_button_size   = 48,
}

--------------------------------------------------------------------------------
-- Interface text
--
-- Every label the OSC draws is looked up by its shared silo-translations
-- catalog key. These English values are the catalog's own English and keep
-- the OSC usable before the host has sent anything. The host publishes the
-- active interface language with "osc-set-locale" (ordinary script-message
-- string arguments: generation, language, direction, then key/value pairs)
-- and again whenever the language changes. Values are data: they are looked
-- up, never executed, and placeholders are filled with plain substitution.
-- Labels that only this desktop OSC has stay English literals (see the Task 5
-- playback localization report for each reason).
--------------------------------------------------------------------------------
-- One table keeps the main chunk well under LuaJIT's 200-local limit.
local i18n = {}
i18n.text_default = {
    ["web.player.exit"] = "Exit",
    ["web.player.chaptersMenu.trigger"] = "Chapters",
    ["web.player.chaptersMenu.heading"] = "Chapters",
    ["web.player.audioMenu.trigger"] = "Audio tracks",
    ["web.player.audioMenu.heading"] = "Audio",
    ["web.player.audioMenu.defaultBadge"] = "Default",
    ["web.player.audioMenu.trackFallback"] = "Track {number}",
    ["web.audiobooks.chapter.fallbackTitle"] = "Chapter {number}",
    ["web.subtitles.menu.off"] = "Off",
    ["web.home.preferences.valueOn"] = "On",
    ["web.player.quality.title"] = "Quality",
    ["web.player.quality.auto"] = "Auto",
    ["web.player.quality.version"] = "Version",
    ["web.player.speed.rate"] = "{rate}×",
    ["web.player.quality.versionPlaying"] = "Playing",
    ["web.player.quality.versionRequested"] = "Requested",
    ["settingsManifest.downloads.default_quality.option.original"] = "Original",
    ["settingsManifest.player.video_gravity.option.fit"] = "Fit",
    ["web.player.controls.fillScreen"] = "Fill screen",
    ["web.player.controls.playbackInfo"] = "Playback info",
    ["web.player.controls.pictureInPictureItem"] = "Picture in picture",
    ["web.issues.actions.reportProblem"] = "Report an issue",
    ["web.player.controls.nextEpisode"] = "Next episode",
    ["web.common.format.channels.stereo"] = "stereo",
    ["web.common.format.bitrate.mbps"] = "{rate} Mbps",
    ["web.common.format.bitrate.kbps"] = "{rate} kbps",
    ["web.common.format.sampleRate"] = "{rate} Hz",
    ["web.common.format.size.bytes"] = "{size} B",
    ["web.common.format.size.kib"] = "{size} KiB",
    ["web.common.format.size.mib"] = "{size} MiB",
    ["web.common.format.size.gib"] = "{size} GiB",
    ["web.markers.kind.intro"] = "Intro",
    ["web.markers.kind.recap"] = "Recap",
    ["web.markers.kind.credits"] = "Credits / Outro",
    ["web.markers.kind.preview"] = "Preview",
    ["introSkip.pill.skip"] = "Skip Intro",
    ["introSkip.pill.undo"] = "Watch Intro",
    ["introSkip.pill.undoCaption"] = "Intro skipped",
    ["marker.skipRecap"] = "Skip Recap",
    ["marker.skipCredits"] = "Skip Credits",
    ["web.player.skip.preview"] = "Skip Preview",
    ["web.player.nextEpisode.seasonEpisode"] = "Season {season} · Episode {episode}",
    ["web.player.nextEpisode.playNow"] = "Play Next Up",
    ["web.player.upNext.heading"] = "Up next",
    ["common.cancel"] = "Cancel",
    ["common.retry"] = "Retry",
    ["common.loading"] = "Loading",
    ["web.player.volume.valueText"] = "Volume {percent}%",
    ["web.player.subtitles.preparingTranslation"] = "Preparing {label} subtitles…",
    ["web.player.subtitles.preparingTranslated"] = "Preparing translated subtitles…",
    ["web.player.watchTogether.title"] = "Watch Party",
    ["web.player.watchTogether.codePending"] = "...",
    ["web.watchTogether.connection.connected"] = "Connected",
    ["web.watchTogether.connection.connecting"] = "Connecting…",
    ["web.player.connection.reconnecting"] = "Reconnecting…",
    ["watchParty.connection.disconnected"] = "Disconnected",
    ["web.player.watchTogether.policy.guestsCanPause"] = "Guests can pause & resume",
    ["web.player.watchTogether.policy.hostOnly"] = "Only you control playback",
    ["web.player.watchTogether.policy.youCanPause"] = "You can pause & resume",
    ["web.player.watchTogether.policy.hostControls"] = "Host controls playback",
    ["web.player.watchTogether.invite"] = "Invite",
    ["web.player.watchTogether.setHostOnly"] = "Host Only",
    ["web.player.watchTogether.allowPause"] = "Allow Pause",
    ["web.player.watchTogether.end"] = "End",
    ["web.player.watchTogether.member.syncing"] = "Syncing",
    ["web.player.room.lowerQuality"] = "Lower quality",
    ["web.player.room.catchingUp"] = "Catching up to the party",
    ["web.player.room.syncing"] = "Syncing playback",
    ["web.watchTogether.endDialog.title"] = "End watch party?",
    ["web.watchTogether.endDialog.description"] = "End the watch party for everyone?",
    ["watchParty.end.confirm"] = "End Party",
    ["web.player.info.title"] = "Playback Info",
    ["web.player.info.section.player"] = "Player",
    ["web.player.info.section.video"] = "Video Info",
    ["web.player.info.section.stream"] = "Playback Stream Info",
    ["web.player.info.section.source"] = "Current Source File",
    ["web.player.info.player"] = "Player",
    ["web.player.info.playMethod"] = "Play method",
    ["web.player.info.protocol"] = "Protocol",
    ["web.player.info.streamType"] = "Stream type",
    ["web.player.info.autoSwitchedFrom"] = "Auto-switched from",
    ["web.player.info.droppedFrames"] = "Dropped frames",
    ["web.player.info.corruptedFrames"] = "Corrupted frames",
    ["web.player.info.videoCodec"] = "Video codec",
    ["web.player.info.audioCodec"] = "Audio codec",
    ["web.player.info.container"] = "Container",
    ["web.player.info.size"] = "Size",
    ["web.player.info.bitrate"] = "Bitrate",
    ["web.player.info.videoBitrate"] = "Video bitrate",
    ["web.player.info.videoRangeType"] = "Video range type",
    ["web.player.info.colorRange"] = "Color range",
    ["web.player.info.colorRangeFull"] = "Full (pc)",
    ["web.player.info.colorRangeLimited"] = "Limited (tv)",
    ["web.player.info.colorRangeUnknown"] = "Unknown",
    ["web.languageName.unknown"] = "Unknown",
    ["web.player.info.audioBitrate"] = "Audio bitrate",
    ["web.player.info.audioChannels"] = "Audio channels",
    ["web.player.info.audioSampleRate"] = "Audio sample rate",
    ["web.subtitles.menu.source.embedded"] = "Embedded",
    ["web.subtitles.menu.source.external"] = "External",
    ["web.subtitles.menu.source.downloaded"] = "Downloaded",
    ["web.subtitles.menu.syncing"] = "Syncing…",
    ["web.subtitles.menu.syncToAudio"] = "Sync to audio",
    ["web.subtitles.menu.resetTiming"] = "Reset timing",
    ["web.subtitles.menu.delay"] = "Delay",
    ["web.subtitles.menu.delayValue"] = "{delay} ms",
    ["web.subtitles.menu.resetDelay"] = "Reset",
    ["web.subtitles.menu.addSubtitles"] = "Add Subtitles…",
    ["web.subtitles.menu.translateWithAi"] = "Translate with AI…",
    ["web.subtitles.menu.generateWithAi"] = "Generate subtitles with AI…",
    ["web.subtitles.menu.appearance"] = "Appearance…",
    ["bufferingQuality.prompt.title"] = "Playback keeps buffering",
    ["bufferingQuality.cantLower"] = "Can't lower quality for this video",
    ["bufferingQuality.lowered"] = "Quality lowered to stop buffering",
    ["bufferingQuality.prompt.lower"] = "Lower quality",
    ["bufferingQuality.prompt.keep"] = "Keep quality",
    ["bufferingQuality.restore"] = "Restore quality",
}
-- Count-dependent messages. The host sends one rendered value per count
-- ("key#N") because plural rules belong to the catalog, not to this script.
i18n.plural_default = {
    ["web.player.nextEpisode.upNextIn"] = { max = 120, english = function(n) return "Up next in " .. n .. "s" end },
    ["web.player.watchTogether.viewerCount"] = { max = 99,
        english = function(n) return n .. (n == 1 and " viewer" or " viewers") end },
    ["web.common.format.channels.count"] = { max = 32, english = function(n) return n .. " ch" end },
}
i18n.language_default = {
    ar = "Arabic", cs = "Czech", da = "Danish", de = "German", el = "Greek", en = "English", es = "Spanish",
    fa = "Persian", fi = "Finnish", fr = "French", he = "Hebrew", hi = "Hindi", hu = "Hungarian",
    id = "Indonesian", is = "Icelandic", it = "Italian", ja = "Japanese", ko = "Korean", nl = "Dutch",
    no = "Norwegian", pl = "Polish", pt = "Portuguese", ro = "Romanian", ru = "Russian", sv = "Swedish",
    ta = "Tamil", te = "Telugu", th = "Thai", tr = "Turkish", uk = "Ukrainian", vi = "Vietnamese", zh = "Chinese",
}
-- Number punctuation and clock designators for the display culture.
i18n.format_default = { decimal = ".", group = ",", am = "AM", pm = "PM" }
local osc_locale = { generation = -1, language = "en", rtl = false, text = {}, format = {} }

local function T(key)
    local value = osc_locale.text[key]
    if value == nil then value = i18n.text_default[key] end
    return value or key
end

-- Fills "{name}" placeholders. Replacement values are inserted literally
-- (a function replacement is never reinterpreted as a pattern).
function i18n.fill(template, args)
    return (tostring(template):gsub("{([%w_]+)}", function(name)
        local value = args and args[name]
        if value == nil then return nil end
        return tostring(value)
    end))
end

local function TF(key, args) return i18n.fill(T(key), args) end

local function TN(key, count)
    local n = math.floor(tonumber(count) or 0)
    local value = osc_locale.text[key .. "#" .. tostring(n)]
    if value ~= nil then return value end
    local plural = i18n.plural_default[key]
    return plural and plural.english(n) or tostring(n)
end

-- Approximate rendered width in Latin-glyph units: wide CJK/kana glyphs
-- count about double, and multi-byte Latin letters count once.
function i18n.units(value)
    local units = 0
    for char in tostring(value or ""):gmatch("[%z\1-\127\194-\244][\128-\191]*") do
        units = units + ((#char >= 3 and char:byte(1) >= 0xE3) and 1.8 or (#char == 4 and 2 or 1))
    end
    return units
end

-- state.skip_label stays the internal marker-action identity; this is what
-- the button shows for it.
i18n.skip_keys = {
    ["Skip Intro"] = "introSkip.pill.skip", ["Watch Intro"] = "introSkip.pill.undo",
    ["Skip Recap"] = "marker.skipRecap", ["Skip Credits"] = "marker.skipCredits",
    ["Skip Preview"] = "web.player.skip.preview",
}
function i18n.skip_text(label)
    local key = i18n.skip_keys[label]
    return key and T(key) or tostring(label or "")
end

function i18n.format(name)
    return osc_locale.format[name] or i18n.format_default[name]
end

-- "%.<places>f" with the display culture's decimal separator.
function i18n.decimal(value, places)
    local text = string.format("%." .. tostring(places or 0) .. "f", tonumber(value) or 0)
    local decimal = i18n.format("decimal")
    if decimal ~= "." then text = text:gsub("%.", function() return decimal end) end
    return text
end

function i18n.grouped(value)
    local digits = tostring(math.floor((tonumber(value) or 0) + 0.5))
    local group = i18n.format("group")
    local formatted = digits
    while true do
        local replaced, count = formatted:gsub("^(-?%d+)(%d%d%d)", "%1\1%2")
        formatted = replaced
        if count == 0 then break end
    end
    return (formatted:gsub("\1", function() return group end))
end

-- Interface language name for a media language code, or nil.
function i18n.language_name(code)
    local base = tostring(code or ""):lower():match("^([^%-_]+)") or ""
    if base == "" then return nil end
    base = i18n.language_aliases and i18n.language_aliases[base] or base
    local value = osc_locale.text["language." .. base]
    if value ~= nil then return value end
    return i18n.language_default[base]
end

-- The host performs Unicode casing in the interface culture; Lua upper is ASCII-only.
function i18n.upper(key, count)
    local lookup = count ~= nil and key .. "#" .. tostring(math.floor(tonumber(count) or 0)) or key
    return osc_locale.text["upper:" .. lookup] or string.upper(count ~= nil and TN(key, count) or T(key))
end

i18n.language_aliases = {
    ara="ar", ces="cs", cze="cs", dan="da", deu="de", ger="de", ell="el", gre="el", eng="en", spa="es",
    fas="fa", per="fa", fin="fi", fra="fr", fre="fr", heb="he", hin="hi", hun="hu", ind="id", isl="is", ice="is", ita="it",
    jpn="ja", kor="ko", nld="nl", dut="nl", nor="no", pol="pl", por="pt", ron="ro", rum="ro", rus="ru", swe="sv",
    tam="ta", tel="te", tha="th", tur="tr", ukr="uk", vie="vi", zho="zh", chi="zh",
}

function i18n.apply(args)
    local generation = tonumber(args[1])
    if not generation or generation < osc_locale.generation then return false end
    local text, format, accepted, ignored = {}, {}, 0, 0
    local i = 4
    while i + 1 <= #args do
        local key, value = tostring(args[i]), args[i + 1]
        local allowed_key = key:match("^upper:(.+)$") or key
        local base, count = allowed_key:match("^(.-)#(%d+)$")
        local valid = type(value) == "string" and #value <= 600
        if valid and key:sub(1, 1) == "@" and i18n.format_default[key:sub(2)] ~= nil then
            format[key:sub(2)] = value
        elseif valid and i18n.text_default[allowed_key] ~= nil then
            text[key] = value
        elseif valid and base and i18n.plural_default[base] and tonumber(count) <= i18n.plural_default[base].max then
            text[key] = value
        elseif valid and key:match("^language%.[a-z][a-z]$") and i18n.language_default[key:sub(10)] ~= nil then
            text[key] = value
        else
            valid = false
        end
        if valid then accepted = accepted + 1 else ignored = ignored + 1 end
        i = i + 2
    end
    osc_locale.generation = generation
    osc_locale.language = tostring(args[2] or "en")
    osc_locale.rtl = args[3] == "rtl"
    osc_locale.text = text
    osc_locale.format = format
    local missing = 0
    for key in pairs(i18n.text_default) do
        if text[key] == nil then missing = missing + 1 end
    end
    mp.commandv("script-message", "silo-locale-applied", tostring(generation), tostring(accepted),
        tostring(ignored), tostring(missing))
    return true
end

--------------------------------------------------------------------------------
-- State
--------------------------------------------------------------------------------
local state = {
    -- Visibility / animation
    visible         = false,
    target_alpha    = 0,       -- 0..1
    current_alpha   = 0,       -- 0..1 (animated)
    last_fade_time  = 0,

    -- Mouse tracking
    mouse_x         = -1,
    mouse_y         = -1,
    mouse_in_bar    = false,
    mouse_in_window = true,
    pressed_control = nil,

    -- Drag state
    dragging_seek   = false,
    dragging_volume = false,
    seek_drag_pos   = 0,       -- 0..1 ratio while dragging
    volume_drag_val = 0,

    -- Stats overlay
    stats_visible   = false,
    stats_scroll_offset = 0,
    stats_scroll_max = 0,
    stats_panel_rect = nil,
    -- Properties from mpv
    time_pos        = 0,
    duration        = 0,
    raw_time_pos    = 0,
    raw_duration    = 0,
    timeline_offset = 0,
    media_duration  = 0,
    can_seek_anywhere = true,
    pause           = false,
    volume          = 100,
    mute            = false,
    fullscreen      = false,
    picture_in_picture = false,
    idle            = true,
    track_list      = {},
    media_title     = "",
    sub_track       = 0,       -- current subtitle track ID (0 = none)
    filename        = "",
    video_params    = nil,
    video_codec     = "",
    audio_codec     = "",
    file_size       = 0,
    video_bitrate   = 0,
    audio_bitrate   = 0,
    demuxer_cache   = nil,

    -- OSD dimensions
    osd_width       = 1920,
    osd_height      = 1080,

    -- Timers
    hide_timer      = nil,
    tick_timer      = nil,

    -- Overlays
    osc_overlay     = nil,
    stats_overlay   = nil,

    -- Cache layout rects for hit-testing
    layout          = {},

    -- Hover tooltip
    seek_hover_time = -1,

    -- Mini-bar mode (OSC disabled)
    osc_disabled    = false,

    -- Media info (from host via osc-set-media-info)
    media_info      = nil,
    play_method_str = "",
    stream_type_str = "",
    protocol_str    = "",
    -- Direct connections path label (osc-set-connection-path); empty hides the row.
    connection_path_str = "",
    stream_codec_video = "",
    stream_codec_audio = "",

    -- Subtitle menu
    subtitle_tracks = {},
    active_subtitle = -1,
    last_subtitle = -1,
    subtitle_menu_visible = false,
    subtitle_menu_overlay = nil,
    subtitle_menu_items = {},
    subtitle_menu_offset = 1,
    subtitle_ai_mode = nil,
    -- The host offers "Report an issue" (osc-set-report-available).
    report_available = false,
    restore_subtitle_focus_after_dialog = false,

    -- Audio track menu
    audio_tracks = {},
    active_audio = -1,
    native_audio_capable = false,
    native_audio_legacy = false,
    native_audio_scope = nil,
    native_subtitle_scope = nil,
    native_subtitle_dialog_request = nil,
    native_menu_sequence = 0,
    native_menu_request = nil,
    native_menu_pointer_block = nil,
    native_dialog_request = nil,
    audio_menu_visible = false,
    audio_menu_overlay = nil,
    audio_menu_items = {},
    audio_menu_offset = 1,

    -- Chapters menu
    chapters = {},
    chapter_menu_visible = false,
    chapter_menu_overlay = nil,
    chapter_menu_items = {},
    chapter_menu_offset = 1,
    chapter_thumbnails = {},
    chapter_thumbnail_requested = {},
    chapter_thumbnail_overlay_visible = {},
    chapter_thumbnail_overlay_signature = {},

    -- Seek-bar previews (trickplay); see "Seek-bar previews" below.
    seek_preview = nil,
    seek_preview_sheets = {},
    seek_preview_focus = nil,
    seek_preview_overlay_signature = nil,
    seek_preview_overlay_file = nil,

    -- Current WebUI Watch Party panel and room-sync state.
    watch_party = nil,
    room_quality_offer = nil,
    watch_party_actions = {},
    watch_party_end_confirm = false,

    -- Watch Companion (osc-set-companion): the rail button, the start chip and the way back
    -- from an earlier line. The panel and the pause card are the host's own windows.
    companion = nil,
    companion_key = "",
    companion_metrics = nil,
    companion_chip_overlay = nil,
    companion_chip_key = "",
    text_probe = nil,
    text_widths = {},
    marker_hold = nil,

    -- The marker editor's draft (osc-set-marker-edit) and the end of its selected region under the pointer.
    marker_edit = nil,
    marker_edge_drag = nil,
    marker_edge_pending = nil,
    marker_edge_serial = 0,
    marker_cursor = false,

    -- Live AI subtitle translation pauses only long enough for the first cue
    -- batch. This independent overlay mirrors VideoPlayer.tsx and remains
    -- visible while the transport HUD fades.
    translation_buffering = false,
    translation_buffering_label = "translated",
    translation_buffering_overlay = nil,
    translation_spinner_frame = -1,

    -- Quality menu
    quality_info        = nil,
    active_quality      = "original",
    quality_switching   = false,
    quality_menu_visible = false,
    quality_menu_overlay = nil,
    quality_menu_items  = {},
    quality_menu_rows   = {},
    quality_menu_scroll = 0,
    keyboard_menu_kind = nil,
    keyboard_menu_index = -1,
    controller_focus_name = nil,
    controller_focus_deadline = 0,

    -- Skip markers (intro/credits)
    intro_start     = 0,
    intro_end       = 0,
    recap_start     = 0,
    recap_end       = 0,
    credits_start   = 0,
    credits_end     = 0,
    preview_start   = 0,
    preview_end     = 0,
    skip_visible    = false,
    skip_label      = "",
    skip_target     = 0,
    marker_prompts  = { duration = 10, pause_grace = 1.5, offers = {}, resolved = {}, attempted = {} },
    skip_overlay    = nil,
    skip_rect       = nil,
    skip_hovered    = false,
    video_skip_back = 10,
    video_skip_forward = 30,
    intro_mode = 'ask',
    auto_skip_intro = false,
    auto_skip_recap = false,
    auto_skip_credits = false,
    marker_content_id = nil,

    -- Episode navigation. The host resolves the previous/next episode and
    -- tells us when the current item belongs to a series.
    series_context    = false,
    prev_ep_available = false,

    -- Next Episode button — shown when the host has a queued next episode
    -- AND we're either in the credits range or the final 5% of duration.
    -- Clicking it sends "silo-next-episode" to the host, which jumps
    -- straight to the next episode without waiting for end-of-file.
    next_ep_available = false,      -- set by osc-set-next-episode
    next_ep_visible   = false,
    next_ep_overlay   = nil,
    next_ep_rect      = nil,
    next_ep_detail    = nil,
    next_ep_countdown_active = false,
    next_ep_countdown_cancelled = false,
    next_ep_countdown_started_at = 0,
    next_ep_countdown_held_at = nil,
    auto_play_next = nil,          -- unresolved until the current playback owner publishes its preference
    next_ep_countdown_remaining = 10,
    next_ep_countdown_overlay = nil,
    next_ep_countdown_actions = {},
    post_roll_active = false,

    -- Pause center indicator — 64x64 translucent circle with a play icon.
    -- Drawn via ASS overlay, shown on pause, hidden on resume.
    pause_indicator_overlay = nil,
    pause_indicator_shown   = false,
    ignore_video_click_until = 0,

    -- Content title (from host via osc-set-title)
    content_title   = "",
    content_subtitle = "",

    -- Notice overlay (admin messages)
    notice_visible  = false,
    notice_title    = "",
    notice_message  = "",
    notice_tone     = "info",
    notice_timer    = nil,
    notice_overlay  = nil,

    -- Persistent playback failure surface. Unlike transient notices this
    -- remains above the transport until Retry or Exit is chosen.
    playback_failure_visible = false,
    playback_failure_title = "",
    playback_failure_message = "",
    playback_failure_can_retry = true,
    playback_failure_switch_automatic = false,
    playback_failure_focus = "retry",
    playback_failure_actions = {},
    playback_failure_overlay = nil,

    -- First-frame / rebuffer feedback. These render in the mpv popup itself;
    -- XAML overlays live behind the native video window and cannot be seen.
    playback_loading = false,
    transport_reloading = false,
    -- Host pause intent, shown while a reload's freeze holds mpv paused.
    transport_reload_paused = nil,
    playback_buffering = false,
    playback_buffering_requested = false,
    playback_buffering_timer = nil,
    playback_wait_overlay = nil,
    playback_spinner_frame = -1,

    -- Still-watching gate (host-owned count, #3917): while set, the credits
    -- region never starts an unattended countdown.
    autoplay_gated = false,
    -- "Ends 2:38 AM" (#3993): the host supplies the profile clock and the
    -- label template; "{time}" is replaced with the live clock text.
    end_time_clock = "12h",
    end_time_pad_hour = true,
    end_time_template = "Ends {time}",
    strong_text = false,
    -- Owned, host-composed BGRA backdrop shown under the first-frame spinner.
    loading_backdrop = nil,
    loading_backdrop_shown = nil,
    loading_backdrop_requested = nil,
}

local function native_dialog_active()
    return state.native_dialog_request ~= nil or state.native_subtitle_dialog_request ~= nil
end

-- A viewer's held request affects controls only. Media time remains authoritative
-- for markers, completion and telemetry while the room/native seek catches up.
local function display_time_pos()
    return state.watch_party and state.room_seek_position or state.time_pos
end

local function update_media_timeline()
    local offset = math.max(tonumber(state.timeline_offset) or 0, 0)
    state.time_pos = math.max(tonumber(state.raw_time_pos) or 0, 0) + offset
    local authoritative = tonumber(state.media_duration) or 0
    if authoritative > 0 then
        state.duration = authoritative
    else
        local raw_duration = tonumber(state.raw_duration) or 0
        state.duration = raw_duration > 0 and (raw_duration + offset) or 0
    end
end

local function credits_marker_is_plausible()
    local dur = state.duration
    if dur <= 0 then return false end
    if state.credits_end <= state.credits_start then return false end
    if state.credits_start < 0 or state.credits_start >= dur then return false end

    -- Server-provided credits markers can be wildly early on some episodes.
    -- Treat credits as actionable only if the marker starts near the tail:
    -- at least within the last 5 minutes, with a 10% allowance for long files.
    local allowed_window = math.max(300, dur * 0.10)
    return (dur - state.credits_start) <= allowed_window
end

-- Fallback ladder labels are resolution identifiers (not translated); the
-- named entries and units follow the interface language.
local quality_tiers = {
    { id = "original",   key = "settingsManifest.downloads.default_quality.option.original" },
    { id = "auto",       key = "web.player.quality.auto" },
    { id = "1080p-high", label = "1080p High",  mbps = 10 },
    { id = "1080p",      label = "1080p",        mbps = 6 },
    { id = "720p-high",  label = "720p High",    mbps = 4 },
    { id = "720p",       label = "720p",          mbps = 2 },
    { id = "480p",       label = "480p",          mbps = 1.5 },
    { id = "420p",       label = "420p",          kbps = 720 },
}

function i18n.rate_kbps(kbps)
    kbps = tonumber(kbps) or 0
    if kbps >= 1000 then
        local mbps = kbps / 1000
        return TF("web.common.format.bitrate.mbps", { rate = i18n.decimal(mbps, mbps % 1 == 0 and 0 or 1) })
    end
    return TF("web.common.format.bitrate.kbps", { rate = i18n.decimal(kbps, 0) })
end

function i18n.original_quality(resolution)
    return T("settingsManifest.downloads.default_quality.option.original") ..
        " (" .. (resolution == "2160p" and "4K" or resolution) .. ")"
end

local quality_resolution_height = {
    ["2160p"] = 2160, ["1440p"] = 1440, ["1080p"] = 1080,
    ["720p"] = 720, ["480p"] = 480, ["420p"] = 420, ["360p"] = 360,
}

local function visible_quality_tiers()
    local result = {}
    local resolution = state.media_info and state.media_info.resolution or ""
    local native_height = quality_resolution_height[resolution] or 0
    local server_qualities = state.quality_info and state.quality_info.qualities
    if type(server_qualities) == "table" then
        for _, quality in ipairs(server_qualities) do
            local id = quality.id or quality.label or ""
            if id ~= "" then
                local label = quality.label or id
                if id == "original" and resolution ~= "" then
                    label = i18n.original_quality(resolution)
                end
                local details = {}
                local bitrate = tonumber(quality.bitrate_kbps) or 0
                if bitrate > 0 then table.insert(details, i18n.rate_kbps(bitrate)) end
                if id == "original" and state.play_method_str and state.play_method_str ~= "" then
                    table.insert(details, 1, state.play_method_str)
                end
                table.insert(result, {
                    id = id,
                    label = label,
                    sublabel = table.concat(details, " · "),
                })
            end
        end
        return result
    end
    for _, tier in ipairs(quality_tiers) do
        local copy = { id = tier.id, label = tier.key and T(tier.key) or tier.label,
            sublabel = tier.mbps and ("~" .. i18n.rate_kbps(tier.mbps * 1000))
                or tier.kbps and ("~" .. i18n.rate_kbps(tier.kbps)) or nil }
        if tier.id == "original" and resolution ~= "" then
            copy.label = i18n.original_quality(resolution)
            local details = {}
            if state.play_method_str and state.play_method_str ~= "" then
                table.insert(details, state.play_method_str)
            end
            local bitrate = state.media_info and state.media_info.bitrate or 0
            if bitrate > 0 then table.insert(details, i18n.rate_kbps(bitrate)) end
            copy.sublabel = table.concat(details, " · ")
        end
        local tier_resolution = string.match(tier.id, "^(%d+p)")
        local tier_height = quality_resolution_height[tier_resolution or ""] or 0
        if tier.id == "original" or tier.id == "auto" or native_height == 0 or tier_height < native_height then
            table.insert(result, copy)
        end
    end
    return result
end

-- QualityMenu.tsx: the gear names what is set. The lit menu entry ("Auto",
-- "1080p"); a plain resolution preference that plays the source as it is
-- ("4K"); "Version" when only source files can be chosen; nothing when the
-- panel holds only the speeds.
local plain_quality_labels = { ["2160p"] = "4K", ["1080p"] = "1080p", ["720p"] = "720p", ["480p"] = "480p" }
local function active_quality_label()
    local tiers = visible_quality_tiers()
    if #tiers > 1 then
        if state.quality_switching then return "…" end
        for _, tier in ipairs(tiers) do
            if tier.id == state.active_quality then return tier.label end
        end
        return plain_quality_labels[state.quality_preference or ""] or T("web.player.quality.title")
    end
    local versions = state.watch_party and {} or (state.quality_info and state.quality_info.versions or {})
    if #versions > 1 then return T("web.player.quality.version") end
    return nil
end

local function quality_choices_available()
    if state.native_speed_scope then return true end
    if not state.quality_info then return false end
    local versions = state.watch_party and {} or (state.quality_info.versions or {})
    return #versions > 1 or #visible_quality_tiers() > 1
end
local function native_menu_active(kind)
    local request = state.native_menu_request
    return request ~= nil and ((request.kind or "audio") == kind
        or (kind == "more" and request.opener == "btn_more"))
end
local function native_menu_input(action)
    if native_dialog_active() then return true end
    local request = state.native_menu_request
    if not request then return false end
    mp.commandv("script-message", "silo-native-menu-input", request.owner,
        tostring(request.sequence), action)
    return true
end

local function consume_video_click()
    state.ignore_video_click_until = mp.get_time() + 0.5
end

-- `automatic` marks marker skips the viewer did not ask for: only a viewer's
-- own seek is evidence that someone is still watching.
local function seek_and_resume(target, flags, automatic, intent)
    local was_paused = mp.get_property_bool("pause")
    if automatic then
        mp.commandv("script-message", "silo-seek-absolute", tostring(target), tostring(not was_paused), "automatic")
    else
        mp.commandv("script-message", "silo-seek-absolute", tostring(target), tostring(not was_paused), intent or "viewer")
    end
end

local function seek_relative_and_resume(delta)
    if state.live_tv.on then
        return state.live_tv.skip(delta < 0 and "back" or "forward")
    end
    local was_paused = mp.get_property_bool("pause")
    mp.commandv("script-message", "silo-seek-relative", tostring(delta), tostring(not was_paused))
end

--------------------------------------------------------------------------------
-- Utility Functions
--------------------------------------------------------------------------------

-- DPI scale factor for 4K+ displays — scales font sizes in menus/stats/overlays
-- Based on OSD width: 1920 = 1.0x, 2560 = 1.33x, 3840 = 2.0x
local function ui_scale()
    local w = state.osd_width
    if w <= 1920 then return 1.0 end
    -- Dampened scaling: sqrt-based so 4K gets ~1.41x instead of 2x.
    -- Linear 2x made text too large and caused quality menu overlap.
    return math.sqrt(w / 1920)
end

-- The WebUI's title strip is readable in CSS pixels, while mpv's ASS canvas
-- is rendered in output pixels. A global sqrt scale keeps menus from becoming
-- oversized, but left the title, S/E label, and timecode undersized at 4K.
-- Scale only that typography against both axes and cap it below 2x so the
-- transport and utility rails keep their current proportions.
local function metadata_scale()
    local width_scale = state.osd_width / 1920
    local height_scale = state.osd_height / 1080
    local surface_scale = math.min(width_scale, height_scale)
    if surface_scale < 1.0 then return 1.0 end
    if surface_scale > 1.75 then return 1.75 end
    return surface_scale
end

-- Format seconds to H:MM:SS or M:SS
local function format_time(seconds)
    if not seconds or seconds < 0 then return "0:00" end
    local s = math.floor(seconds)
    local h = math.floor(s / 3600)
    local m = math.floor((s % 3600) / 60)
    local sec = s % 60
    if h > 0 then
        return string.format("%d:%02d:%02d", h, m, sec)
    else
        return string.format("%d:%02d", m, sec)
    end
end

-- "Ends 2:38 AM" (upstream usePlayerEndTime.ts): the wall-clock time playback
-- finishes at the current speed, counted at 1x in a Watch Party. It keeps
-- moving while paused (the clock advances) and is hidden while the length is
-- unknown or nothing remains. The host supplies the profile clock/template.
local function end_time_label(position)
    local duration = tonumber(state.duration) or 0
    local remaining = duration - (tonumber(position) or 0)
    if duration <= 0 or not (remaining > 0) or remaining == math.huge then return nil end
    local speed = 1
    if not state.watch_party then speed = tonumber(mp.get_property_number("speed", 1)) or 1 end
    if not (speed > 0) then speed = 1 end
    -- A channel's times are in one zone, which it names: this one agrees with its head's.
    local zone = state.live_tv.program
    local at = math.floor(os.time() + remaining / speed)
    local finish = zone and os.date("!*t", at + (tonumber(zone.zone_seconds) or 0)) or os.date("*t", at)
    if type(finish) ~= "table" then return nil end
    local text
    if state.end_time_clock == "24h" then
        text = string.format(state.end_time_pad_hour and "%02d:%02d" or "%d:%02d", finish.hour, finish.min)
    else
        local hour = finish.hour % 12
        if hour == 0 then hour = 12 end
        text = string.format("%d:%02d %s", hour, finish.min, finish.hour < 12 and i18n.format("am") or i18n.format("pm"))
    end
    if zone and tostring(zone.zone or "") ~= "" then text = text .. " " .. zone.zone end
    return (state.end_time_template:gsub("{time}", function() return text end))
end

-- Clamp value between min and max
local function clamp(val, lo, hi)
    if val < lo then return lo end
    if val > hi then return hi end
    return val
end

-- Check if point (px, py) is inside rectangle {x, y, w, h}
local function point_in_rect(px, py, rect)
    return px >= rect.x and px <= rect.x + rect.w
       and py >= rect.y and py <= rect.y + rect.h
end

-- Compact transport and docked controls can sit outside the bottom HUD.
function state.hit_hud(mx, my)
    if state.live_tv.list_open() then return false end
    if state.live_tv.on then return state.live_tv.hit(mx, my) end
    if state.live_tv.on_program(mx, my) then return true end
    local layout = state.layout
    if layout.bar_hit and point_in_rect(mx, my, layout.bar_hit) then return true end
    for _, name in ipairs({"btn_play", "btn_skip_back", "btn_skip_fwd", "btn_prev_ep", "btn_next_ep",
        "btn_quality", "btn_companion", "btn_more", "btn_cc", "btn_fullscreen", "seek_bar"}) do
        if layout[name] and point_in_rect(mx, my, layout[name]) then return true end
    end
    return false
end

local function ass_color(bgr_hex)
    return "\\1c&H" .. bgr_hex .. "&"
end

-- ASS border/outline color
local function ass_bord_color(bgr_hex)
    return "\\3c&H" .. bgr_hex .. "&"
end

-- ASS alpha tag (primary fill)
local function ass_alpha(hex_alpha)
    return "\\1a&H" .. hex_alpha .. "&"
end

-- Blend alpha hex with master opacity (0..1)
local function blend_alpha(base_hex, master_opacity)
    local base = tonumber(base_hex, 16) or 0
    -- base: 00=opaque, FF=transparent
    -- Effective transparency = base + (1-base/255)*(1-master_opacity)*255
    local base_opacity = 1.0 - (base / 255.0)
    local final_opacity = base_opacity * master_opacity
    local final_alpha = math.floor((1.0 - final_opacity) * 255 + 0.5)
    final_alpha = clamp(final_alpha, 0, 255)
    return string.format("%02X", final_alpha)
end

-- Get current OSD dimensions
local function update_osd_dimensions()
    local dim = mp.get_property_native("osd-dimensions")
    if dim then
        if dim.w and dim.w > 0 then state.osd_width = dim.w end
        if dim.h and dim.h > 0 then state.osd_height = dim.h end
    end
end

--------------------------------------------------------------------------------
-- ASS Drawing Helpers
--------------------------------------------------------------------------------

-- Draw a filled rectangle
local function draw_rect(ass, x1, y1, x2, y2, color, alpha, master_alpha)
    local a = blend_alpha(alpha, master_alpha)
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format(
        "{\\an7\\bord0\\shad0%s%s\\p1}m %d %d l %d %d %d %d %d %d{\\p0}",
        ass_color(color), ass_alpha(a),
        math.floor(x1), math.floor(y1),
        math.floor(x2), math.floor(y1),
        math.floor(x2), math.floor(y2),
        math.floor(x1), math.floor(y2)
    ))
end

-- Draw a filled rounded rectangle (approximated with sharp corners for simplicity)
local function draw_rounded_rect(ass, x1, y1, x2, y2, r, color, alpha, master_alpha, clip_right)
    local a = blend_alpha(alpha, master_alpha)
    r = math.min(r, math.floor((x2 - x1) / 2), math.floor((y2 - y1) / 2))
    -- Use bezier curves for rounded corners
    local k = 0.5522847498  -- bezier control point factor for circle approximation
    local kr = math.floor(r * k)
    ass:new_event()
    ass:pos(0, 0)
    if clip_right then
        ass:append(string.format("{\\clip(%d,%d,%d,%d)}", x1, y1, clip_right, y2))
    end
    ass:append(string.format(
        "{\\an7\\bord0\\shad0%s%s\\p1}" ..
        "m %d %d " ..       -- start at top-left + r
        "l %d %d " ..       -- top edge to top-right - r
        "b %d %d %d %d %d %d " ..  -- top-right corner
        "l %d %d " ..       -- right edge to bottom-right - r
        "b %d %d %d %d %d %d " ..  -- bottom-right corner
        "l %d %d " ..       -- bottom edge to bottom-left + r
        "b %d %d %d %d %d %d " ..  -- bottom-left corner
        "l %d %d " ..       -- left edge to top-left + r
        "b %d %d %d %d %d %d " ..  -- top-left corner
        "{\\p0}",
        ass_color(color), ass_alpha(a),
        -- start: top-left corner, offset right by r
        math.floor(x1 + r), math.floor(y1),
        -- top-right - r
        math.floor(x2 - r), math.floor(y1),
        -- top-right corner bezier
        math.floor(x2 - r + kr), math.floor(y1),
        math.floor(x2), math.floor(y1 + r - kr),
        math.floor(x2), math.floor(y1 + r),
        -- bottom-right - r
        math.floor(x2), math.floor(y2 - r),
        -- bottom-right corner bezier
        math.floor(x2), math.floor(y2 - r + kr),
        math.floor(x2 - r + kr), math.floor(y2),
        math.floor(x2 - r), math.floor(y2),
        -- bottom-left + r
        math.floor(x1 + r), math.floor(y2),
        -- bottom-left corner bezier
        math.floor(x1 + r - kr), math.floor(y2),
        math.floor(x1), math.floor(y2 - r + kr),
        math.floor(x1), math.floor(y2 - r),
        -- top-left + r (back to near start)
        math.floor(x1), math.floor(y1 + r),
        -- top-left corner bezier
        math.floor(x1), math.floor(y1 + r - kr),
        math.floor(x1 + r - kr), math.floor(y1),
        math.floor(x1 + r), math.floor(y1)
    ))
end

-- Draw a filled circle
local function draw_circle(ass, cx, cy, r, color, alpha, master_alpha)
    local a = blend_alpha(alpha, master_alpha)
    local k = math.floor(r * 0.5522847498)
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format(
        "{\\an7\\bord0\\shad0%s%s\\p1}" ..
        "m %d %d " ..
        "b %d %d %d %d %d %d " ..
        "b %d %d %d %d %d %d " ..
        "b %d %d %d %d %d %d " ..
        "b %d %d %d %d %d %d " ..
        "{\\p0}",
        ass_color(color), ass_alpha(a),
        math.floor(cx), math.floor(cy - r),
        -- top to right
        math.floor(cx + k), math.floor(cy - r),
        math.floor(cx + r), math.floor(cy - k),
        math.floor(cx + r), math.floor(cy),
        -- right to bottom
        math.floor(cx + r), math.floor(cy + k),
        math.floor(cx + k), math.floor(cy + r),
        math.floor(cx), math.floor(cy + r),
        -- bottom to left
        math.floor(cx - k), math.floor(cy + r),
        math.floor(cx - r), math.floor(cy + k),
        math.floor(cx - r), math.floor(cy),
        -- left to top
        math.floor(cx - r), math.floor(cy - k),
        math.floor(cx - k), math.floor(cy - r),
        math.floor(cx), math.floor(cy - r)
    ))
end

-- libass sizes fonts by Windows ascent plus descent. CSS sizes them by em.
state.hud_font_scale = mp.get_property_native("osd-font") == "Plus Jakarta Sans" and 1.652 or 1

-- WebUI Bolder roles. The bundled font selects Regular for 520, synthetic
-- medium for 600, and the same Bold face at 700, 750 and 800. Give the last
-- two a small fill-colored stroke so their emphasis remains visible.
local bolder_weight = { secondary = 600, label = 700, emphasis = 750, badge = 800 }

local function draw_text(ass, x, y, text, font_size, color, alpha, master_alpha, alignment, font_name, bold, weight)
    local a = blend_alpha(alpha, master_alpha)
    local an = alignment or 5  -- default center
    local fn = font_name or ""
    local b_tag = ""
    if state.strong_text and weight then
        b_tag = "\\b" .. weight
        if weight > 700 then
            local border = font_size * (weight == bolder_weight.badge and 0.03 or 0.018)
            b_tag = b_tag .. string.format("\\bord%.2f\\3a&H%s&", border, a) .. ass_bord_color(color)
        end
    elseif bold then
        b_tag = "\\b1"
    end
    local fn_tag = ""
    if fn ~= "" then fn_tag = "\\fn" .. fn end
    ass:new_event()
    ass:pos(math.floor(x), math.floor(y))
    ass:append(string.format(
        "{\\an%d\\bord0\\shad0\\fs%d%s%s%s%s}%s",
        an,
        math.floor(font_size * (font_name and 1 or state.hud_font_scale) + 0.5),
        fn_tag, b_tag,
        ass_color(color), ass_alpha(a),
        text
    ))
end

-- Draw a gradient rectangle (vertical, from top_alpha to bot_alpha)
local function draw_gradient(ass, x1, y1, x2, y2, color, top_alpha, bot_alpha, master_alpha, steps)
    local ta, ba = tonumber(top_alpha, 16), tonumber(bot_alpha, 16)
    steps = math.max(1, math.min(steps or 16, math.ceil(y2 - y1), math.abs(ta - ba)))
    local h = (y2 - y1) / steps
    for i = 0, steps - 1 do
        local t = i / steps
        -- Interpolate alpha
        local ia = math.floor(ta + (ba - ta) * t + 0.5)
        local alpha_hex = string.format("%02X", ia)
        draw_rect(ass, x1, y1 + i * h, x2, y1 + (i + 1) * h, color, alpha_hex, master_alpha)
    end
end

--------------------------------------------------------------------------------
-- Icon Drawing (using ASS draw primitives for clean geometric icons)
--------------------------------------------------------------------------------

-- Transport SVGs share a 24-unit viewBox. Encode the static paths once at
-- eight subpixels per unit; libass scales them at render time.
-- Both helpers live on state, not as main-chunk locals: LuaJIT allows 200
-- locals per function and native fixtures prepend their own to this script.
function state.transport_path(path, mirrored)
    return (path:gsub("([%d%.%-]+) ([%d%.%-]+)", function(x, y)
        return string.format("%d %d", math.floor((mirrored and 24 - x or x) * 8 + .5), math.floor(y * 8 + .5))
    end))
end

function state.draw_transport_path(ass, cx, cy, size, path, color, alpha, master_alpha)
    ass:new_event()
    ass:pos(cx - size / 2, cy - size / 2)
    ass:append(string.format("{\\an7\\bord0\\shad0%s%s\\fscx%.3f\\fscy%.3f\\p4}%s{\\p0}",
        ass_color(color), ass_alpha(blend_alpha(alpha, master_alpha)), size * 100 / 24, size * 100 / 24, path))
end

config.play_path = state.transport_path("m 5 5 b 5 3.45 6.68 2.49 8.01 3.27 l 20.01 10.27 b 21.34 11.05 21.34 12.95 20.01 13.73 l 8.01 20.73 b 6.68 21.51 5 20.55 5 19 l 5 5")
local function draw_play_icon(ass, cx, cy, size, color, alpha, master_alpha)
    state.draw_transport_path(ass, cx + size / 24, cy, size * 24 / 18, config.play_path, color, alpha, master_alpha)
end

local function draw_pause_icon(ass, cx, cy, size, color, alpha, master_alpha)
    local u = size / 18
    for _, left in ipairs({-7, 2}) do
        draw_rounded_rect(ass, cx + left * u, cy - 9 * u, cx + (left + 5) * u, cy + 9 * u,
            u, color, alpha, master_alpha)
    end
end

do
    -- Open ring with a right-angle arrowhead. A filled outline avoids libass
    -- closing a stroked SVG arc across the gap.
    local points = {}
    local function arc_point(command, angle, radius)
        local t = math.rad(angle)
        points[#points + 1] = string.format("%s %.3f %.3f", command, 12 + radius * math.cos(t), 12 + radius * math.sin(t))
    end
    for angle = 180, -136, -4 do arc_point(angle == 180 and "m" or "l", angle, 9.8) end
    points[#points + 1] = "l 3.8 6.1 l 3.8 3 l 2.2 3 l 2.2 8.8 l 8.1 8.8 l 8.1 7.2 l 4.8 7.2"
    for angle = -136, 180, 4 do arc_point("l", angle, 8.2) end
    local path = table.concat(points, " ")
    config.skip_paths = {back = state.transport_path(path), forward = state.transport_path(path, true)}
end

local function draw_skip_arrow_icon(ass, cx, cy, size, color, alpha, master_alpha, direction, label)
    state.draw_transport_path(ass, cx, cy, size * 5 / 6, config.skip_paths[direction], color, alpha, master_alpha)
    draw_text(ass, cx, cy + size * .02, label, math.floor(size * .27 + .5), color, alpha, master_alpha, 5, nil, true, bolder_weight.badge)
end

local function draw_skip_back_icon(ass, cx, cy, size, color, label, master_alpha)
    draw_skip_arrow_icon(ass, cx, cy, size, color, "00", master_alpha, "back", label)
end

local function draw_skip_fwd_icon(ass, cx, cy, size, color, label, master_alpha)
    draw_skip_arrow_icon(ass, cx, cy, size, color, "00", master_alpha, "forward", label)
end

local function draw_circle_outline(ass, cx, cy, r, thickness, color, alpha, master_alpha)
    local a = blend_alpha(alpha, master_alpha)
    local k = math.floor(r * 0.5522847498)
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format(
        "{\\an7\\bord%.2f\\shad0\\1a&HFF&\\3c&H%s&\\3a&H%s&\\p1}" ..
        "m %d %d b %d %d %d %d %d %d " ..
        "b %d %d %d %d %d %d b %d %d %d %d %d %d " ..
        "b %d %d %d %d %d %d{\\p0}",
        thickness, color, a,
        math.floor(cx), math.floor(cy - r),
        math.floor(cx + k), math.floor(cy - r), math.floor(cx + r), math.floor(cy - k), math.floor(cx + r), math.floor(cy),
        math.floor(cx + r), math.floor(cy + k), math.floor(cx + k), math.floor(cy + r), math.floor(cx), math.floor(cy + r),
        math.floor(cx - k), math.floor(cy + r), math.floor(cx - r), math.floor(cy + k), math.floor(cx - r), math.floor(cy),
        math.floor(cx - r), math.floor(cy - k), math.floor(cx - k), math.floor(cy - r), math.floor(cx), math.floor(cy - r)
    ))
end

local function ass_escape_text(value)
    local text = tostring(value or "")
    -- libass has no backslash escape: "\\N" still renders a line break and
    -- "\\h" a hard space. Break every backslash sequence with a zero-width
    -- no-break space, as mpv's own OSC does, so media and server text renders
    -- literally.
    text = text:gsub("\\", "\\\239\187\191")
    text = text:gsub("{", "\\{")
    text = text:gsub("}", "\\}")
    text = text:gsub("[\r\n]+", " ")
    return text
end

-- Truncate to at most max_chars code points without splitting a UTF-8 sequence.
local function truncate_chars(value, max_chars)
    local text = tostring(value or "")
    local count, byte_index = 0, 1
    while byte_index <= #text do
        if count == max_chars - 1 then
            local rest_index, rest = byte_index, 0
            while rest_index <= #text and rest < 2 do
                local first = text:byte(rest_index)
                rest_index = rest_index + ((first >= 0xF0 and 4) or (first >= 0xE0 and 3) or (first >= 0xC0 and 2) or 1)
                rest = rest + 1
            end
            if rest > 1 then return text:sub(1, byte_index - 1) .. "…" end
            return text
        end
        local first = text:byte(byte_index)
        byte_index = byte_index + ((first >= 0xF0 and 4) or (first >= 0xE0 and 3) or (first >= 0xC0 and 2) or 1)
        count = count + 1
    end
    return text
end

-- Approximate CSS text-overflow: ellipsis without splitting UTF-8 codepoints.
-- ASS does not expose text measurement, so the average glyph width is derived
-- from the same Segoe UI sizes used by the WebUI HUD.
local function truncate_display_text(value, max_width, font_size)
    local text = tostring(value or "")
    if text == "" or not max_width or max_width <= 0 then return "" end

    local max_chars = math.max(1, math.floor(max_width / math.max(1, font_size * 0.56)))
    local starts = {}
    local byte_index = 1
    while byte_index <= #text do
        table.insert(starts, byte_index)
        local first = text:byte(byte_index)
        local length = 1
        if first and first >= 0xF0 then
            length = 4
        elseif first and first >= 0xE0 then
            length = 3
        elseif first and first >= 0xC0 then
            length = 2
        end
        byte_index = byte_index + length
    end

    if #starts <= max_chars then return text end
    if max_chars <= 3 then return "..." end
    local end_byte = (starts[max_chars - 1] or (#text + 1)) - 1
    return text:sub(1, end_byte) .. "..."
end

local function wrap_display_text(value, max_chars, max_lines)
    local text = tostring(value or ""):gsub("[\r\n]+", " ")
    local lines = {}
    local current = ""
    max_chars = math.max(8, max_chars or 60)
    max_lines = math.max(1, max_lines or 3)

    for word in text:gmatch("%S+") do
        local candidate = current == "" and word or (current .. " " .. word)
        if #candidate <= max_chars or current == "" then
            current = candidate
        else
            table.insert(lines, current)
            current = word
            if #lines >= max_lines then break end
        end
    end
    if current ~= "" and #lines < max_lines then table.insert(lines, current) end
    if #lines == 0 then table.insert(lines, "") end
    if #lines == max_lines and #table.concat(lines, " ") < #text then
        local last = lines[#lines]
        lines[#lines] = last:sub(1, math.max(1, max_chars - 3)) .. "..."
    end
    return lines
end

local function chapter_at_time(seconds)
    local last = nil
    for _, chapter in ipairs(state.chapters or {}) do
        local chapter_start = tonumber(chapter.start_seconds) or 0
        local chapter_end = tonumber(chapter.end_seconds) or math.huge
        last = chapter
        if seconds >= chapter_start and seconds < chapter_end then
            return chapter
        end
    end
    return last
end

-- Official MARKER_DOT_COLORS: the Tailwind 400 shades of blue, orange, purple and cyan, in sRGB/BGR.
local marker_regions = {
    { key = "intro", label = "Intro", color = "FFA251" },
    { key = "recap", label = "Recap", color = "0489FF" },
    { key = "credits", label = "Credits / Outro", color = "FF7AC2" },
    { key = "preview", label = "Preview", color = "F2D300" },
}

local show_osc -- forward declaration; marker editor can open before input setup
function state.should_tick()
    return not state.osc_disabled and (not state.idle or state.playback_loading or
        state.playback_buffering or state.transport_reloading or state.live_tv.on)
end

local function request_tick()
    if state.tick_timer and state.should_tick() and not state.tick_timer:is_enabled() then
        state.last_fade_time = mp.get_time()
        state.tick_timer:resume()
    end
end

local function each_marker_range(visit)
    for _, marker in ipairs(marker_regions) do
        if state.marker_edit then
            -- The bar shows the draft; the skip pills keep to the saved markers.
            local range = state.marker_edit.ranges[marker.key]
            if range then visit(marker, range.start, range.finish) end
        elseif type(state.marker_segments) == "table" then
            for _, segment in ipairs(state.marker_segments) do
                if segment.kind == marker.key then
                    visit(marker, tonumber(segment.start_seconds) or 0, tonumber(segment.end_seconds) or 0)
                end
            end
        else
            visit(marker, tonumber(state[marker.key .. "_start"]) or 0, tonumber(state[marker.key .. "_end"]) or 0)
        end
    end
end

local function marker_at_time(seconds)
    local match = nil
    each_marker_range(function(marker, marker_start, marker_end)
        if marker_end > marker_start and seconds >= marker_start and seconds <= marker_end then
            if not match or (marker_end - marker_start) < (match.finish - match.start) then
                match = {
                    label = marker.label,
                    key = marker.key,
                    color = marker.color,
                    start = marker_start,
                    finish = marker_end,
                }
            end
        end
    end)
    return match
end

-- The marker editor on the seek bar (official SeekBar.tsx). The host owns the draft and its panel
-- (osc-set-marker-edit); the bar draws the draft and moves the ends of the selected region. An end is
-- drawn where the pointer has it at once, and the host hears of it once per tick. Its answers carry the
-- number of the move they are for, so a late one never pulls the end back.
function state.set_marker_edit(data)
    local before = state.marker_edit
    if not data then
        state.marker_edit, state.marker_edge_drag, state.marker_edge_pending = nil, nil, nil
        state.point_marker_cursor()
        if before then show_osc() end
        return
    end
    data.ranges = type(data.ranges) == "table" and data.ranges or {}
    if not before or before.opening ~= data.opening then
        state.marker_edge_serial, state.marker_edge_drag, state.marker_edge_pending = 0, nil, nil
    elseif before.kind == data.kind and (tonumber(data.serial) or 0) < state.marker_edge_serial then
        data.ranges[data.kind] = before.ranges[data.kind]
    elseif not data.ranges[data.kind] or before.kind ~= data.kind then
        state.marker_edge_drag, state.marker_edge_pending = nil, nil
    end
    state.marker_edit = data
    if not before then show_osc() end
    request_tick()
end

-- Where a marker time is on the bar. A stored range can run past the end of the file.
function state.marker_x(seconds)
    local sb = state.layout.seek_bar
    return sb.x1 + (sb.x2 - sb.x1) * clamp(seconds / state.duration, 0, 1)
end

function state.marker_handle_at(mx, my)
    local edit, sb = state.marker_edit, state.layout.seek_bar
    local range = edit and edit.ranges[edit.kind]
    if not range or not sb or state.duration <= 0 or state.osc_disabled then return nil end
    local sc = ui_scale()
    if math.abs(my - sb.draw_y) > 10 * sc then return nil end
    -- Both ends past the file sit at the end of the bar: the start is on top there, so it can be dragged back.
    local past = range.start >= state.duration
    local start_away, finish_away = math.abs(mx - state.marker_x(range.start)), math.abs(mx - state.marker_x(range.finish))
    -- The playhead is drawn over the handles and keeps its own press.
    local head_x, head_y = mx - state.marker_x(display_time_pos()), my - sb.draw_y
    if not past and head_x * head_x + head_y * head_y <= (config.seek_thumb_radius * sc) ^ 2 then return nil end
    if start_away <= 10 * sc and (past or start_away < finish_away) then return "start" end
    return finish_away <= 10 * sc and "finish" or nil
end

function state.drag_marker_edge(mx)
    local edge, edit, sb = state.marker_edge_drag, state.marker_edit, state.layout.seek_bar
    local range = edge and edit and edit.ranges[edit.kind]
    if not range or not sb or state.duration <= 0 or mx == state.marker_press_x then return end
    -- A press within the handle's hit area is not a drag until the pointer moves horizontally.
    state.marker_press_x = nil
    local seconds = clamp((mx - sb.x1) / (sb.x2 - sb.x1), 0, 1) * state.duration
    -- The host's own rule: the ends stay half a second apart.
    if edge == "start" then seconds = math.max(0, math.min(seconds, range.finish - 0.5))
    else seconds = math.min(state.duration, math.max(seconds, range.start + 0.5)) end
    seconds = math.floor(seconds * 1000 + 0.5) / 1000
    if seconds == range[edge] then return end
    range[edge] = seconds
    state.marker_edge_serial, state.marker_edge_pending = state.marker_edge_serial + 1, edge
end

function state.send_marker_edge()
    local edge, edit = state.marker_edge_pending, state.marker_edit
    state.marker_edge_pending = nil
    local range = edge and edit and edit.ranges[edit.kind]
    if not range then return end
    mp.commandv("script-message", "silo-marker-edge", tostring(edit.opening), edit.kind, edge,
        string.format("%.3f", range[edge]), tostring(state.marker_edge_serial))
end

function state.finish_marker_edge()
    if not state.marker_edge_drag then return end
    state.send_marker_edge()
    state.marker_edge_drag = nil
    request_tick()
end

-- cursor-ew-resize over a handle and while it is dragged.
function state.point_marker_cursor()
    local over = state.marker_edge_drag ~= nil or (state.marker_edit ~= nil and state.current_alpha > 0.1
        and state.mouse_in_window == true and state.marker_handle_at(state.mouse_x, state.mouse_y) ~= nil)
    if over == (state.marker_cursor == true) then return end
    state.marker_cursor = over
    mp.commandv("script-message", "silo-marker-cursor", over and "true" or "false")
end

-- One region of the draft: brighter and taller than the bar, the selected one with a fine ring.
function state.draw_marker_draft(ass, marker, first, last, draw_y, sc, ma)
    if state.duration <= 0 or not first or not last or last <= first then return end
    local x1, x2 = state.marker_x(first), state.marker_x(last)
    if x2 <= x1 then return end
    x2 = math.max(x2, x1 + 1)
    local active = marker.key == state.marker_edit.kind
    local half = (active and 6 or 5) * sc
    local radius = math.min(half, (x2 - x1) / 2)
    if active then
        local ring, r = math.max(1, sc), math.floor(radius)
        local k = math.floor(r * 0.4477)
        local l, t, rr, b = math.floor(x1), math.floor(draw_y - half), math.floor(x2), math.floor(draw_y + half)
        ass:new_event()
        ass:pos(0, 0)
        ass:append(string.format("{\\an7\\bord%.2f\\shad0\\1a&HFF&%s\\3a&H%s&\\p1}m %d %d l %d %d b %d %d %d %d %d %d l %d %d "
            .. "b %d %d %d %d %d %d l %d %d b %d %d %d %d %d %d l %d %d b %d %d %d %d %d %d{\\p0}",
            ring, ass_bord_color(config.text_color), blend_alpha("33", ma),
            l + r, t, rr - r, t, rr - k, t, rr, t + k, rr, t + r, rr, b - r,
            rr, b - k, rr - k, b, rr - r, b, l + r, b, l + k, b, l, b - k, l, b - r,
            l, t + r, l, t + k, l + k, t, l + r, t))
    end
    draw_rounded_rect(ass, x1, draw_y - half, x2, draw_y + half, radius, marker.color, "40", ma)
end

-- The two handles of the selected region, under the playhead.
function state.draw_marker_handles(ass, draw_y, sc, ma)
    local range = state.marker_edit.ranges[state.marker_edit.kind]
    if not range or state.duration <= 0 then return end
    for _, edge in ipairs({ "start", "finish" }) do
        local x = state.marker_x(range[edge])
        draw_rounded_rect(ass, x - 4 * sc - 1, draw_y - 8 * sc, x + 4 * sc + 1, draw_y + 11 * sc, 4 * sc, "000000", "C6", ma)
        draw_rounded_rect(ass, x - 3 * sc - 1, draw_y - 8 * sc - 1, x + 3 * sc + 1, draw_y + 8 * sc + 1, 3 * sc + 1, "000000", "99", ma)
        draw_rounded_rect(ass, x - 3 * sc, draw_y - 8 * sc, x + 3 * sc, draw_y + 8 * sc, 3 * sc, "FFFFFF", "00", ma)
    end
end

-- The live time of the handle being dragged, over it.
function state.draw_marker_time(ass, sb, sc, ma)
    local edge, edit = state.marker_edge_drag, state.marker_edit
    local range = edge and edit and edit.ranges[edit.kind]
    if not range or state.duration <= 0 then return end
    local label, time = tostring((edit.labels or {})[edge] or ""), format_time(range[edge])
    local width = math.floor(math.max(i18n.units(label) * 12 * 0.58, i18n.units(time) * 14 * 0.62) * sc + 24 * sc)
    local x = clamp(state.marker_x(range[edge]), sb.x1 + 28 * sc, sb.x2 - 28 * sc)
    local bottom = sb.draw_y - math.floor(12 * sc)
    local top = bottom - math.floor(52 * sc)
    draw_rounded_rect(ass, x - width / 2, top, x + width / 2, bottom, math.floor(8 * sc), "171717", "0D", ma)
    draw_text(ass, x, top + 16 * sc, ass_escape_text(label), math.floor(12 * sc), "B3BABD", "00", ma, 5, nil, false, bolder_weight.label)
    draw_text(ass, x, top + 34 * sc, time, math.floor(14 * sc), config.text_color, "00", ma, 5, nil, true, bolder_weight.label)
end

-- Next episode icon — filled SkipForward glyph matching the WebUI's
-- lucide SkipForward control: one play triangle followed by an end bar.
-- Keep this deliberately separate from draw_skip_fwd_icon so the next-
-- episode action can never be mistaken for another timed seek button.
do
    local path = "m 17.97 4.28 b 18.75 3.20 21 4.47 21 6 l 21 18 b 21 19.56 19.30 20.52 17.97 19.72 l 7.97 13.72 b 6.67 12.94 6.67 11.05 7.97 10.27 l 17.97 4.28 " ..
        "m 2 4 b 2 2.7 4 2.7 4 4 l 4 20 b 4 21.3 2 21.3 2 20 l 2 4"
    config.prev_episode_path = state.transport_path(path)
    config.next_episode_path = state.transport_path(path, true)
end

local function draw_next_episode_icon(ass, cx, cy, size, color, alpha, master_alpha)
    state.draw_transport_path(ass, cx, cy, size * .94, config.next_episode_path, color, alpha, master_alpha)
end

local function draw_prev_episode_icon(ass, cx, cy, size, color, alpha, master_alpha)
    state.draw_transport_path(ass, cx, cy, size * .94, config.prev_episode_path, color, alpha, master_alpha)
end

-- Volume icon (speaker shape)
local function draw_volume_icon(ass, cx, cy, size, color, alpha, master_alpha, vol, is_muted)
    local a = blend_alpha(alpha, master_alpha)
    local s = size * 0.4
    -- Speaker body (small rectangle + cone)
    -- Rectangle part
    local rw = s * 0.35
    local rh = s * 0.6
    draw_rect(ass,
        cx - s * 0.5, cy - rh / 2,
        cx - s * 0.5 + rw, cy + rh / 2,
        color, alpha, master_alpha)
    -- Cone part (triangle)
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format(
        "{\\an7\\bord0\\shad0%s%s\\p1}" ..
        "m %d %d l %d %d %d %d %d %d{\\p0}",
        ass_color(color), ass_alpha(a),
        math.floor(cx - s * 0.5 + rw), math.floor(cy - rh / 2),
        math.floor(cx + s * 0.15), math.floor(cy - s * 0.75),
        math.floor(cx + s * 0.15), math.floor(cy + s * 0.75),
        math.floor(cx - s * 0.5 + rw), math.floor(cy + rh / 2)
    ))
    if is_muted then
        -- Draw X for mute
        local xo = s * 0.55
        local xs = s * 0.35
        -- Line 1 of X (top-left to bottom-right, drawn as thin rect rotated... use two thick lines)
        draw_text(ass, cx + xo + xs * 0.5, cy, "x", math.floor(size * 0.4), color, alpha, master_alpha, 5, nil, true)
    else
        -- Sound waves (arcs approximated as curved lines)
        if vol > 0 then
            -- Small arc
            local arc_x = cx + s * 0.3
            local arc_r = s * 0.35
            ass:new_event()
            ass:pos(0, 0)
            ass:append(string.format(
                "{\\an7\\bord%.1f\\shad0%s%s\\1a&HFF&%s\\p1}" ..
                "m %d %d b %d %d %d %d %d %d{\\p0}",
                size * 0.08,
                ass_color(color), "\\3a&H" .. a .. "&",
                ass_bord_color(color),
                math.floor(arc_x), math.floor(cy - arc_r),
                math.floor(arc_x + arc_r * 0.9), math.floor(cy - arc_r * 0.5),
                math.floor(arc_x + arc_r * 0.9), math.floor(cy + arc_r * 0.5),
                math.floor(arc_x), math.floor(cy + arc_r)
            ))
        end
        if vol > 50 then
            -- Larger arc
            local arc_x = cx + s * 0.3
            local arc_r = s * 0.65
            ass:new_event()
            ass:pos(0, 0)
            ass:append(string.format(
                "{\\an7\\bord%.1f\\shad0%s%s\\1a&HFF&%s\\p1}" ..
                "m %d %d b %d %d %d %d %d %d{\\p0}",
                size * 0.08,
                ass_color(color), "\\3a&H" .. a .. "&",
                ass_bord_color(color),
                math.floor(arc_x), math.floor(cy - arc_r),
                math.floor(arc_x + arc_r * 0.9), math.floor(cy - arc_r * 0.5),
                math.floor(arc_x + arc_r * 0.9), math.floor(cy + arc_r * 0.5),
                math.floor(arc_x), math.floor(cy + arc_r)
            ))
        end
    end
end

-- Fullscreen icon (four corner brackets)
local function draw_fullscreen_icon(ass, cx, cy, size, color, alpha, master_alpha, is_fullscreen)
    local s = size * 0.28
    local t = math.max(size * 0.07, 2)  -- line thickness
    local corner_len = s * 0.6

    if not is_fullscreen then
        -- Expand: corners pointing outward
        -- Top-left
        draw_rect(ass, cx - s, cy - s, cx - s + corner_len, cy - s + t, color, alpha, master_alpha)
        draw_rect(ass, cx - s, cy - s, cx - s + t, cy - s + corner_len, color, alpha, master_alpha)
        -- Top-right
        draw_rect(ass, cx + s - corner_len, cy - s, cx + s, cy - s + t, color, alpha, master_alpha)
        draw_rect(ass, cx + s - t, cy - s, cx + s, cy - s + corner_len, color, alpha, master_alpha)
        -- Bottom-left
        draw_rect(ass, cx - s, cy + s - t, cx - s + corner_len, cy + s, color, alpha, master_alpha)
        draw_rect(ass, cx - s, cy + s - corner_len, cx - s + t, cy + s, color, alpha, master_alpha)
        -- Bottom-right
        draw_rect(ass, cx + s - corner_len, cy + s - t, cx + s, cy + s, color, alpha, master_alpha)
        draw_rect(ass, cx + s - t, cy + s - corner_len, cx + s, cy + s, color, alpha, master_alpha)
    else
        -- Collapse: elbows near center, arms extend outward toward corners
        local g = s * 0.35  -- gap from center for elbow positions
        -- Top-left: elbow at (cx-g, cy-g), arms extend left and up
        draw_rect(ass, cx - g - corner_len, cy - g, cx - g, cy - g + t, color, alpha, master_alpha)
        draw_rect(ass, cx - g, cy - g - corner_len, cx - g + t, cy - g, color, alpha, master_alpha)
        -- Top-right: elbow at (cx+g, cy-g), arms extend right and up
        draw_rect(ass, cx + g, cy - g, cx + g + corner_len, cy - g + t, color, alpha, master_alpha)
        draw_rect(ass, cx + g - t, cy - g - corner_len, cx + g, cy - g, color, alpha, master_alpha)
        -- Bottom-left: elbow at (cx-g, cy+g), arms extend left and down
        draw_rect(ass, cx - g - corner_len, cy + g - t, cx - g, cy + g, color, alpha, master_alpha)
        draw_rect(ass, cx - g, cy + g, cx - g + t, cy + g + corner_len, color, alpha, master_alpha)
        -- Bottom-right: elbow at (cx+g, cy+g), arms extend right and down
        draw_rect(ass, cx + g, cy + g - t, cx + g + corner_len, cy + g, color, alpha, master_alpha)
        draw_rect(ass, cx + g - t, cy + g, cx + g, cy + g + corner_len, color, alpha, master_alpha)
    end
end

-- Exit/close icon (X)
local function draw_exit_icon(ass, cx, cy, size, color, alpha, master_alpha)
    local a = blend_alpha(alpha, master_alpha)
    local s = size * 0.25
    local t = size * 0.045
    -- Two rotated rectangles forming X, using ASS drawing
    -- Diagonal 1: top-left to bottom-right
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format(
        "{\\an7\\bord0\\shad0%s%s\\p1}" ..
        "m %d %d l %d %d %d %d %d %d{\\p0}",
        ass_color(color), ass_alpha(a),
        math.floor(cx - s - t), math.floor(cy - s),
        math.floor(cx - s + t), math.floor(cy - s),
        math.floor(cx + s + t), math.floor(cy + s),
        math.floor(cx + s - t), math.floor(cy + s)
    ))
    -- Diagonal 2: top-right to bottom-left
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format(
        "{\\an7\\bord0\\shad0%s%s\\p1}" ..
        "m %d %d l %d %d %d %d %d %d{\\p0}",
        ass_color(color), ass_alpha(a),
        math.floor(cx + s - t), math.floor(cy - s),
        math.floor(cx + s + t), math.floor(cy - s),
        math.floor(cx - s + t), math.floor(cy + s),
        math.floor(cx - s - t), math.floor(cy + s)
    ))
end

-- Filled diagonal stroke used by Lucide-style chevrons and disabled icons.
local function draw_diagonal_stroke(ass, x1, y1, x2, y2, thickness, color, alpha, master_alpha)
    local dx = x2 - x1
    local dy = y2 - y1
    local length = math.max(0.001, math.sqrt(dx * dx + dy * dy))
    local px = -dy / length * thickness / 2
    local py = dx / length * thickness / 2
    local a = blend_alpha(alpha, master_alpha)
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format(
        "{\\an7\\bord0\\shad0%s%s\\p1}m %d %d l %d %d %d %d %d %d{\\p0}",
        ass_color(color), ass_alpha(a),
        math.floor(x1 + px), math.floor(y1 + py),
        math.floor(x2 + px), math.floor(y2 + py),
        math.floor(x2 - px), math.floor(y2 - py),
        math.floor(x1 - px), math.floor(y1 - py)
    ))
end

-- The WebUI minimize affordance is a downward Lucide chevron, not a
-- Windows minimize bar. Keep the native player visually identical.
local function draw_minimize_chevron_icon(ass, cx, cy, size, color, alpha, master_alpha)
    local half = size * 0.28
    local rise = size * 0.13
    local thickness = math.max(1.5, size * 0.075)
    draw_diagonal_stroke(ass, cx - half, cy - rise, cx, cy + rise,
        thickness, color, alpha, master_alpha)
    draw_diagonal_stroke(ass, cx, cy + rise, cx + half, cy - rise,
        thickness, color, alpha, master_alpha)
end

-- Lucide Settings and Info utility glyphs. Drawing these geometrically avoids
-- platform-dependent Segoe symbol substitutions in the active native popup.
local function draw_settings_icon(ass, cx, cy, size, color, alpha, master_alpha)
    -- Six rounded teeth around the 3-unit bore of the WebUI's 24-unit Settings glyph.
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format("{\\an7\\bord%.2f\\shad0\\1a&HFF&\\3c&H%s&\\3a&H%s&\\p4}",
        size / 24, color, blend_alpha(alpha, master_alpha)))
    for tooth = 0, 5 do
        local angle = tooth * math.pi / 3
        local c, s = math.cos(angle), math.sin(angle)
        local function point(x, y)
            return string.format(" %d %d", math.floor(8 * (cx + size / 24 * (x*c - y*s))),
                math.floor(8 * (cy + size / 24 * (x*s + y*c))))
        end
        if tooth == 0 then ass:append("m" .. point(-2.33,-7.86)) end
        ass:append(" b" .. point(-2.10,-10.70) .. point(2.10,-10.70) .. point(2.33,-7.86)
            .. " b" .. point(2.48,-6.20) .. point(4.12,-5.18) .. point(5.65,-5.95))
    end
    ass:append("{\\p0}")
    draw_circle_outline(ass, cx, cy, size / 8, size / 24, color, alpha, master_alpha)
end

local function draw_info_icon(ass, cx, cy, size, color, alpha, master_alpha)
    local thickness = math.max(1.3, size * 0.075)
    draw_circle_outline(ass, cx, cy, size * 0.40, thickness,
        color, alpha, master_alpha)
    draw_circle(ass, cx, cy - size * 0.20, thickness * 0.72,
        color, alpha, master_alpha)
    draw_rounded_rect(ass, cx - thickness / 2, cy - size * 0.03,
        cx + thickness / 2, cy + size * 0.25, thickness / 2,
        color, alpha, master_alpha)
end

--------------------------------------------------------------------------------
-- Layout Computation
--------------------------------------------------------------------------------

local _layout_w, _layout_h = 0, 0
local _layout_next_ep = nil
local _layout_prev_ep = nil
local _layout_series = nil
local _layout_audio_count = -1
local _layout_chapter_count = -1
local _layout_party = false
local _layout_compact = nil
local _layout_labels = nil

-- #3993 rail values: "English 5.1" on audio, the subtitle language (or Off)
-- and "Chapters" on wide full-width rails.
local function channel_label(channels)
    channels = tonumber(channels) or 0
    if channels == 8 then return "7.1" end
    if channels == 6 then return "5.1" end
    if channels == 2 then return T("web.common.format.channels.stereo") end
    if channels == 1 then return "Mono" end
    return channels > 0 and TN("web.common.format.channels.count", channels) or ""
end

local function language_label(track)
    local name = track and (i18n.language_name(track.language) or track.language_name or track.language) or ""
    name = tostring(name or "")
    if name == "" or name == "und" then return "" end
    return name
end

local function rail_labels()
    local audio = ""
    for i, track in ipairs(state.audio_tracks or {}) do
        local index = tonumber(track.index) or (i - 1)
        if index == state.active_audio then
            local parts = {}
            local language = language_label(track)
            if language ~= "" then table.insert(parts, language) end
            local channels = channel_label(track.channels)
            if channels ~= "" then table.insert(parts, channels) end
            audio = table.concat(parts, " ")
            break
        end
    end
    local subtitle = T("web.subtitles.menu.off")
    if (tonumber(state.active_subtitle) or -1) >= 0 then
        subtitle = T("web.home.preferences.valueOn")
        for _, track in ipairs(state.subtitle_tracks or {}) do
            if track.index == state.active_subtitle then
                local language = language_label(track)
                if language ~= "" then subtitle = language end
                break
            end
        end
    end
    return { btn_audio = audio, btn_cc = subtitle, btn_chapters = T("web.player.chaptersMenu.trigger") }
end

-- Watch Companion parts of the layout and of the drawing hang on `state`: the main chunk is close to
-- LuaJIT's limit of 200 locals, and compute_layout and render_osc to its limit of 60 upvalues.

-- How wide a label is drawn, in output pixels: mpv measures it once per text, size and frame.
-- An estimate stands in where it cannot. The event is a line that ends at the right edge of the
-- frame: where it starts is exact, while the end of what libass draws is rounded up to its tiles.
function state.text_width(event, estimate)
    local key = event .. "|" .. state.osd_width .. "x" .. state.osd_height
    if state.text_widths[key] then return state.text_widths[key] end
    local probe = state.text_probe or mp.create_osd_overlay("ass-events")
    state.text_probe = probe
    probe.data, probe.res_x, probe.res_y = event, state.osd_width, state.osd_height
    probe.hidden, probe.compute_bounds = true, true
    local ok, box = pcall(function() return probe:update() end)
    local width = ok and type(box) == "table" and tonumber(box.x0) and state.osd_width - box.x0 or 0
    if width <= 0 then return estimate end
    -- A few labels at a time: a new title or a new size starts over.
    if (state.text_width_count or 0) >= 16 then state.text_widths, state.text_width_count = {}, 0 end
    state.text_widths[key], state.text_width_count = math.ceil(width), (state.text_width_count or 0) + 1
    return state.text_widths[key]
end

-- "Previously on" and its dimmer part, at the size the chip draws them.
function state.chip_label(ass, x, y, parts, sc, alignment)
    local size, small = math.floor(14 * sc), math.floor(12 * sc)
    local text = ass_escape_text(parts.before or "")
    if (parts.sub or "") ~= "" then
        text = text .. string.format("{\\b0\\fs%d%s}", math.floor(small * state.hud_font_scale + 0.5), ass_color(config.dim_text_color))
            .. ass_escape_text(parts.sub)
    end
    if (parts.after or "") ~= "" then
        text = text .. string.format("{\\b1\\fs%d%s}", math.floor(size * state.hud_font_scale + 0.5), ass_color(config.text_color))
            .. ass_escape_text(parts.after)
    end
    draw_text(ass, x, y, text, size, config.text_color, "00", 1, alignment or 4, nil, true, bolder_weight.label)
end

-- The way back sits in the top bar after Exit, or under it on a narrow player. The start chip stands
-- under the bar whether or not the controls show; a short landscape player keeps it in the free end
-- of the top row. Where both would share a place, the way back takes it.
function state.layout_companion_top(L, companion, W, sc, roomy, left, top, exit_end)
    local h = math.floor(44 * sc)
    L.btn_back, L.btn_back_x, L.back_pill, L.btn_chip = nil, nil, nil, nil
    local text = type(companion.back) == "string" and companion.back ~= "" and companion.back or nil
    if text then
        local below = not roomy and not L.short_landscape
        local x = below and left or exit_end + math.floor(8 * sc)
        local y = below and top + h + math.floor(8 * sc) or top
        local right = L.btn_party and not below and L.btn_party.x - math.floor(8 * sc) or W - left
        -- .hud-back-chip: 0.875rem, a 1.25rem arrow, 0.5rem, the label, 0.375rem, then a 2.75rem dismiss.
        local close_w = math.floor(44 * sc)
        local probe = assdraw.ass_new()
        draw_text(probe, W, h, ass_escape_text(text), math.floor(14 * sc), config.text_color, "00", 1, 6, nil, true, bolder_weight.label)
        local natural = math.floor(48 * sc) + state.text_width(probe.text, i18n.units(text) * 14 * 0.58 * sc) + close_w
        local w = math.max(close_w * 2, math.min(natural, right - x))
        L.back_pill = { x = x, y = y, w = w, h = h, cy = y + h / 2, whole = w >= natural }
        L.btn_back = { x = x, y = y, w = w - close_w, h = h, cx = x + (w - close_w) / 2, cy = y + h / 2 }
        L.btn_back_x = { x = x + w - close_w, y = y, w = close_w, h = h, cx = x + w - close_w / 2, cy = y + h / 2 }
    end
    local chip = type(companion.chip) == "table" and companion.chip or nil
    if chip and not (text and (not roomy or L.short_landscape)) then
        local parts = not roomy and type(chip.compact) == "table" and chip.compact or chip.full or {}
        -- .hud-glass-btn--text: 0.875rem, a 1.25rem icon, 0.5rem, the label, 1.125rem.
        local probe = assdraw.ass_new()
        state.chip_label(probe, W, h, parts, sc, 6)
        local natural = math.floor(60 * sc) + state.text_width(probe.text, ((i18n.units(parts.before or "")
            + i18n.units(parts.after or "")) * 14 * 0.58 + i18n.units(parts.sub or "") * 12 * 0.56) * sc)
        local w = math.min(natural, W - 2 * left)
        -- One that does not fit is cut: the dimmer part first.
        if w < natural then
            local room, size = w - math.floor(60 * sc), math.floor(14 * sc)
            local before = truncate_display_text((parts.before or "") .. (parts.after or ""), room, size)
            parts = { before = before, sub = truncate_display_text(parts.sub or "", room - i18n.units(before) * size * 0.56, math.floor(12 * sc)) }
        end
        local beside = L.short_landscape and not (state.watch_party and state.watch_party.visible)
        local x = beside and W - left - w or left
        local y = beside and top or math.floor((roomy and 80 or 64) * sc)
        L.btn_chip = { x = x, y = y, w = w, h = h, cx = x + w / 2, cy = y + h / 2, parts = parts }
    end
    -- The drawer of a short landscape player runs to the top edge, so the top bar steps back.
    if companion.open and L.short_landscape then
        for _, name in ipairs({ "btn_minimize", "btn_exit", "btn_back", "btn_back_x", "back_pill" }) do
            local rect = L[name]
            if rect then rect.y, rect.cy = -10 * h, -10 * h end
        end
    end
end

-- The host's panel ends above the controls and its card stands under the top bar. It is told once
-- per layout: the height of the controls, the bottom of the top bar and the frame, in pixels.
function state.report_companion_metrics(L, W, H, sc)
    if not state.companion then return end
    local controls_top = L.seek_bar.y
    if L.touch and H >= W then controls_top = math.min(controls_top, L.metadata.y - 22 * sc) end
    local top_end = L.short_landscape and 0 or L.btn_minimize.y + L.btn_minimize.h
    local metrics = { math.floor(H - controls_top), math.floor(top_end), math.floor(W), math.floor(H),
        L.floating_transport and "floating" or "row" }
    local key = table.concat(metrics, "|")
    if key == state.companion_metrics then return end
    state.companion_metrics = key
    mp.commandv("script-message", "silo-companion-metrics", tostring(metrics[1]), tostring(metrics[2]),
        tostring(metrics[3]), tostring(metrics[4]), metrics[5])
end

local function compute_layout()
    if state.live_tv.on then return state.live_tv.layout() end
    update_osd_dimensions()
    local W = state.osd_width
    local H = state.osd_height
    local has_native_party = state.native_party_scope ~= nil and state.watch_party ~= nil and state.watch_party.visible == true
    local labels = rail_labels()
    local quality_label = active_quality_label()
    local speed_badge = nil
    if state.native_speed_scope and math.abs((state.playback_speed or 1) - 1) > 0.001 then
        local hundredths = math.floor(state.playback_speed * 100 + 0.5)
        local places = hundredths % 100 == 0 and 0 or (hundredths % 10 == 0 and 1 or 2)
        speed_badge = TF("web.player.speed.rate", { rate = i18n.decimal(hundredths / 100, places) })
    end
    local label_signature = labels.btn_audio .. "\0" .. labels.btn_cc .. "\0" .. tostring(osc_locale.generation)
        .. "\0" .. tostring(quality_label) .. "\0" .. tostring(speed_badge) .. state.live_tv.program_signature()
    local aspect = state.touch_input and mp.get_property_number("video-out-params/aspect", 0) or 0
    local contain = aspect > 0 and mp.get_property_number("panscan", 0) == 0
    -- Skip recomputation if dimensions unchanged
    if W == _layout_w and H == _layout_h and _layout_next_ep == state.next_ep_available
        and _layout_prev_ep == state.prev_ep_available
        and _layout_series == state.series_context
        and _layout_audio_count == #state.audio_tracks
        and _layout_chapter_count == #state.chapters
        and state.layout_quality_available == quality_choices_available()
        and _layout_party == has_native_party
        and _layout_labels == label_signature and state.layout.touch == state.touch_input
        and state.layout.aspect == aspect and state.layout.contain == contain
        and state.layout.companion == state.companion_key
        and state.layout.bar then return end
    _layout_w, _layout_h = W, H
    _layout_next_ep = state.next_ep_available
    _layout_prev_ep = state.prev_ep_available
    _layout_series = state.series_context
    _layout_audio_count = #state.audio_tracks
    _layout_chapter_count = #state.chapters
    state.layout_quality_available = quality_choices_available()
    _layout_party = has_native_party
    _layout_labels = label_signature
    local L = state.layout
    local sc = ui_scale()
    L.touch, L.aspect, L.contain = state.touch_input, aspect, contain
    L.companion = state.companion_key
    local companion = state.companion or {}
    local compact = L.touch or W < math.floor(1024 * sc)
    if _layout_compact ~= nil and _layout_compact ~= compact then
        -- The More sheet lists different rows per layout. A sheet opened for
        -- the other layout must not retain input or visibility.
        if state.compact_menu_visible then
            state.controller_focus_name = nil
            state.controller_focus_deadline = 0
        end
        state.compact_menu_visible = false
        state.compact_menu_items = {}
        for name in pairs(L) do
            if name:sub(1, 9) == "overflow_" then L[name] = nil end
        end
    end
    _layout_compact = compact
    L.compact = compact
    -- .player-hud: 2rem sides and bottom from 40rem of width, 1rem and 0.75rem below.
    local roomy = W >= math.floor(640 * sc)
    local pad = math.floor((roomy and config.bar_padding_x or 16) * sc)
    local docked = L.touch and contain and H > W and aspect > 0 and (H - W / aspect) / 2 >= 240 * sc
    local short_touch = L.touch and not docked and H < 260 * sc
    local side_slots = state.series_context and (state.prev_ep_available or state.next_ep_available) and 4 or 2
    local large_dock = docked and (side_slots * (48 + 20) + 72 + 32) * sc <= W
    local tight_dock = docked and (side_slots * (48 + 12) + 60 + 32) * sc > W
    -- The Companion button takes room in the row, so with it the transport leaves the row sooner.
    local row_min = (companion.button and 896 or 768) * sc
    local main_size = math.floor((short_touch and 44 or large_dock and 72 or config.button_size) * sc)
    local small_size = math.floor((short_touch and 44 or config.small_button_size) * sc)
    local gap = math.floor((short_touch and 8 or tight_dock and 6 or large_dock and 20 or not docked and compact and roomy and 20 or 12) * sc)
    local bottom_padding = math.floor((roomy and config.bar_padding_bottom or 12) * sc)
    local bottom_row = not compact and main_size or not L.touch and W >= row_min and 60 * sc or 44 * sc
    local controls_y = H - bottom_padding - bottom_row / 2
    -- SeekBar's 44px pointer target sits 0.75rem above the full transport row
    -- (mt-3) and 0.25rem above a compact one (mt-1).
    local seek_y = H - bottom_padding - bottom_row - math.floor((compact and 26 or 34) * sc)
    local rail_y = controls_y
    L.floating_transport = compact and (L.touch or W < row_min) and not short_touch
    L.short_landscape = W > H and H <= math.floor(512 * sc)
    -- An open companion panel takes the end of the player. The floating transport centres in
    -- what is left, with tighter gaps, and on a narrow player smaller discs.
    local aside = 0
    if companion.open and L.floating_transport and (roomy or L.short_landscape) then
        local span = 384 * (tonumber(companion.scale) or 1)
        if L.short_landscape then span = math.min(span, W * 0.55) end
        aside = span / 2
        gap = math.floor(clamp((W - span - 264 * sc) / 4, 6 * sc, 20 * sc))
        if W < 672 * sc then main_size, small_size = math.floor(44 * sc), math.floor(44 * sc) end
    end
    if docked then
        seek_y = (H + W / aspect) / 2 + 50 * sc
        controls_y = seek_y + 30 * sc + main_size / 2
        rail_y = controls_y + main_size / 2 + 26 * sc
    elseif L.floating_transport then
        local dock_top = seek_y - 22 * sc - state.live_tv.head_room(sc)
        controls_y = math.min(H / 2, (64 * sc + dock_top) / 2)
        if H / 2 + main_size / 2 + 8 * sc <= dock_top then controls_y = H / 2 end
    elseif compact and not short_touch then
        controls_y = H - 20 * sc - main_size / 2
    end
    local hud_height = math.floor((compact and 128 or config.hud_height) * sc)

    -- The current WebUI uses a transparent cinema HUD, not an opaque bar.
    L.bar = { x = 0, y = H - hud_height, w = W, h = hud_height }
    L.gradient = { x = 0, y = L.bar.y - math.floor(config.gradient_height * sc), w = W, h = L.bar.h + math.floor(config.gradient_height * sc) }

    -- Main transport is locked to the exact frame center.
    L.btn_play = {
        x = W / 2 - main_size / 2 - aside, y = controls_y - main_size / 2,
        w = main_size, h = main_size, cx = W / 2 - aside, cy = controls_y
    }
    L.btn_skip_back = {
        x = L.btn_play.x - gap - small_size, y = controls_y - small_size / 2,
        w = small_size, h = small_size,
        cx = L.btn_play.x - gap - small_size / 2, cy = controls_y
    }
    L.btn_skip_fwd = {
        x = L.btn_play.x + main_size + gap, y = controls_y - small_size / 2,
        w = small_size, h = small_size,
        cx = L.btn_play.x + main_size + gap + small_size / 2, cy = controls_y
    }
    if state.series_context and state.prev_ep_available then
        L.btn_prev_ep = {
            x = L.btn_skip_back.x - gap - small_size, y = controls_y - small_size / 2,
            w = small_size, h = small_size,
            cx = L.btn_skip_back.x - gap - small_size / 2, cy = controls_y
        }
    else
        L.btn_prev_ep = nil
    end
    if state.next_ep_available then
        L.btn_next_ep = {
            x = L.btn_skip_fwd.x + small_size + gap, y = controls_y - small_size / 2,
            w = small_size, h = small_size,
            cx = L.btn_skip_fwd.x + small_size + gap + small_size / 2, cy = controls_y
        }
    else
        L.btn_next_ep = nil
    end

    -- Top-left chrome matches VideoPlayer.tsx (.hud-top-chrome): a glass
    -- minimize disc and the Exit pill, 0.5rem apart; 1.5rem from the top and
    -- 2rem from the side from 40rem of width, 1rem from both below it.
    local top = math.floor((roomy and 24 or 16) * sc)
    local chrome_left = math.floor((roomy and 32 or 16) * sc)
    local top_button_size = math.floor(44 * sc)
    L.btn_minimize = { x = chrome_left, y = top, w = top_button_size, h = top_button_size,
        cx = chrome_left + top_button_size / 2, cy = top + top_button_size / 2 }
    -- .hud-glass-btn--text: 0.875rem and 1.125rem sides, a 1.25rem icon, 0.5rem gap, the label.
    local exit_w = math.max(math.floor(84 * sc), math.floor((60 + i18n.units(T("web.player.exit")) * 14 * 0.56) * sc))
    local exit_x = chrome_left + top_button_size + math.floor(8 * sc)
    L.btn_exit = { x = exit_x, y = top, w = exit_w, h = top_button_size,
        cx = exit_x + exit_w / 2, cy = top + top_button_size / 2 }
    -- The open companion panel holds the party card's corner.
    if has_native_party and not companion.open then
        local width = math.floor(math.min(224 * sc, math.max(80, W - 180 * sc)))
        local height = math.floor(76 * sc)
        L.btn_party = { x = W - top - width, y = top, w = width, h = height,
            cx = W - top - width / 2, cy = top + height / 2 }
    else L.btn_party = nil end
    state.layout_companion_top(L, companion, W, sc, roomy, chrome_left, top, exit_x + exit_w)

    -- Right utility rail (#3993 full row): volume | audio, subtitles,
    -- chapters | settings, More, fullscreen. Picture in picture, Fit and
    -- Playback info live in More. Compact rails keep subtitles, settings,
    -- More and fullscreen; the rest is in More.
    -- .hud-icon-btn: 2.75rem tall and at least as wide; the full rail's gap is 0.375rem.
    local utility_size = math.floor(44 * sc)
    local utility_gap = math.floor((docked and 12 or compact and 4 or 6) * sc)
    local rx_cursor = W - pad
    local function place_utility(width)
        width = width or utility_size
        rx_cursor = rx_cursor - width
        local rect = { x = rx_cursor, y = rail_y - utility_size / 2, w = width, h = utility_size,
            cx = rx_cursor + width / 2, cy = rail_y }
        rx_cursor = rx_cursor - utility_gap
        return rect
    end
    -- A 1px hairline with 0.375rem of margin on each side, inside the rail's gaps.
    local function place_divider()
        rx_cursor = rx_cursor - math.floor(6 * sc) - math.max(1, math.floor(sc))
        local x = rx_cursor
        rx_cursor = rx_cursor - math.floor(6 * sc) - utility_gap
        return x
    end
    -- Wide rails spell out each menu's value, laptop rails drop the settings
    -- label and float the volume slider (upstream: labels from 96rem, slider
    -- and settings label from 80rem). Native keeps the transport exactly on the
    -- centreline, so the richest arrangement that clears it is chosen.
    local label_font = math.floor(13 * sc)
    local transport_right = L.btn_next_ep and (L.btn_next_ep.x + L.btn_next_ep.w)
        or (L.btn_skip_fwd.x + L.btn_skip_fwd.w)
    local tiers = compact and { { labels = false, quality_label = W >= 960 * sc, volume = false } } or {
        { labels = W >= math.floor(1536 * sc), quality_label = true, volume = true },
        { labels = false, quality_label = true, volume = true },
        { labels = false, quality_label = false, volume = true },
        { labels = false, quality_label = false, volume = false },
    }
    for tier_index, tier in ipairs(tiers) do
        rx_cursor = W - pad
        local function rail_width(name)
            if not tier.labels then return utility_size end
            local label = labels[name] or ""
            if label == "" then return utility_size end
            local text_w = math.min(math.floor(144 * sc), math.floor(i18n.units(label) * label_font * 0.58))
            -- .hud-rail-btn: 0.625rem, the 1.375rem icon, 0.375rem gap, the label, 0.875rem.
            return math.floor(52 * sc) + text_w
        end
        L.btn_fill, L.btn_pip, L.btn_stats = nil, nil, nil
        L.btn_fullscreen = place_utility()
        L.btn_more = place_utility()
        -- .hud-icon-btn--labeled: the gear, then its value, then a changed speed
        -- as a badge. Without the value the badge still rides on the gear.
        local show_quality_label = tier.quality_label and quality_label ~= nil and (compact or W >= 1280 * sc)
        local badge_w = speed_badge and (math.floor(i18n.units(speed_badge) * 11 * 0.6 * sc) + math.floor(10 * sc)) or 0
        local quality_w = utility_size
        if show_quality_label then
            quality_w = math.floor(52 * sc) + math.floor(i18n.units(quality_label) * label_font * 0.6)
                + (speed_badge and (badge_w + math.floor(6 * sc)) or 0)
        elseif speed_badge then
            quality_w = math.floor(42 * sc) + badge_w + math.floor(14 * sc)
        end
        L.btn_quality = quality_choices_available() and place_utility(quality_w) or nil
        if L.btn_quality then
            L.btn_quality.show_label = show_quality_label
            L.btn_quality.label = show_quality_label and quality_label or nil
            L.btn_quality.badge = speed_badge
            L.btn_quality.badge_w = badge_w
        end
        L.rail_dividers = nil
        L.btn_companion = nil
        if not compact then
            L.rail_dividers = { 0, place_divider() }
            L.btn_companion = companion.button and place_utility() or nil
            L.btn_chapters = #state.chapters > 0 and place_utility(rail_width("btn_chapters")) or nil
            L.btn_cc = place_utility(rail_width("btn_cc"))
            L.btn_audio = #state.audio_tracks > 0 and place_utility(rail_width("btn_audio")) or nil
            for _, name in ipairs({ "btn_chapters", "btn_cc", "btn_audio" }) do
                if L[name] then L[name].label = tier.labels and labels[name] ~= "" and labels[name] or nil end
            end
            L.rail_dividers[1] = place_divider()
            -- Tailwind's `hidden sm:block` removes the volume group on compact
            -- rails; laptop-wide rails keep only the mute button.
            if tier.volume and W >= 1280 * sc then
                local volume_w = math.floor((W >= math.floor(1600 * sc) and config.volume_bar_width or 72) * sc)
                rx_cursor = rx_cursor - volume_w
                L.volume_bar = {
                    x = rx_cursor, y = controls_y - math.floor(config.volume_bar_height * sc) / 2,
                    w = volume_w, h = math.floor(config.volume_bar_height * sc), cy = controls_y
                }
                rx_cursor = rx_cursor - math.floor(8 * sc) + utility_gap -- the group's own 0.5rem gap
            else
                L.volume_bar = nil
            end
            L.volume_inline = L.volume_bar
            L.btn_volume = place_utility()
            -- Laptop rails (player-hud.css below 80rem): the slider rises above
            -- the mute button while the pointer is on either, on a small pill,
            -- instead of taking a place in the row.
            L.volume_pop = nil
            if not L.volume_inline then
                local pop_w = math.floor(96 * sc)
                local pop_cy = L.btn_volume.y - math.floor(22 * sc)
                L.volume_pop = {
                    x = L.btn_volume.cx - pop_w / 2, y = pop_cy - math.floor(config.volume_bar_height * sc) / 2,
                    w = pop_w, h = math.floor(config.volume_bar_height * sc), cy = pop_cy,
                }
            end
            L.utility_divider_x = L.rail_dividers[1]
        else
            L.btn_companion = companion.button and place_utility() or nil
            L.btn_cc = place_utility()
            L.btn_chapters, L.btn_audio = nil, nil
            L.volume_bar, L.volume_inline, L.volume_pop = nil, nil, nil
            L.utility_divider_x = nil
            L.btn_volume = nil
        end
        if compact or rx_cursor >= transport_right + math.floor(16 * sc) then break end
    end
    if docked then
        local shift = (W - (L.btn_fullscreen.x + L.btn_fullscreen.w + L.btn_cc.x)) / 2
        for _, name in ipairs({"btn_cc", "btn_companion", "btn_quality", "btn_more", "btn_fullscreen"}) do
            local rect = L[name]
            if rect then rect.x, rect.cx = rect.x + shift, rect.cx + shift end
        end
    elseif short_touch then
        local left = L.btn_prev_ep and L.btn_prev_ep.x or L.btn_skip_back.x
        local shift = pad - left
        local wrap = transport_right + shift + utility_gap > L.btn_cc.x
        for _, name in ipairs({"btn_play", "btn_skip_back", "btn_skip_fwd", "btn_prev_ep", "btn_next_ep"}) do
            local rect = L[name]
            if rect then
                rect.x, rect.cx = rect.x + shift, rect.cx + shift
                if wrap then rect.y, rect.cy = rect.y - 48 * sc, rect.cy - 48 * sc end
            end
        end
        if wrap then seek_y = seek_y - 48 * sc end
    elseif not L.floating_transport then
        -- When transport and utilities share a row, give up title space first.
        local rail_left = L.btn_volume and L.btn_volume.x or L.btn_cc.x
        local shift = math.ceil(transport_right + math.floor(16 * sc) - rail_left)
        if shift > 0 then
            for _, name in ipairs({ "btn_play", "btn_skip_back", "btn_skip_fwd", "btn_prev_ep", "btn_next_ep" }) do
                local rect = L[name]
                if rect then rect.x, rect.cx = rect.x - shift, rect.cx - shift end
            end
        end
    end

    -- Full rails: the seek bar spans the whole row and the times sit with
    -- the title. Compact rails flank the bar with elapsed and remaining.
    local seek_x1 = pad + math.floor(6 * sc)
    local seek_x2 = W - pad - math.floor(6 * sc)
    if compact then
        -- .hud-time: at least 3.25rem; a 0.75rem gap, then the bar's own 0.375rem inset,
        -- so the thumb at either end clears the numbers.
        local time_w = math.floor(52 * sc)
        local time_h = math.floor(20 * sc)
        L.time_elapsed = { x = pad, y = seek_y - time_h / 2, w = time_w, h = time_h }
        L.time_remaining = { x = W - pad - time_w, y = seek_y - time_h / 2, w = time_w, h = time_h }
        seek_x1 = pad + time_w + math.floor(18 * sc)
        seek_x2 = W - pad - time_w - math.floor(18 * sc)
    else
        L.time_elapsed, L.time_remaining = nil, nil
    end
    L.seek_bar = {
        x = seek_x1, y = seek_y - math.floor(22 * sc),
        w = seek_x2 - seek_x1, h = math.floor(44 * sc),
        draw_y = seek_y,
        x1 = seek_x1,
        x2 = seek_x2
    }
    local left_transport_x = L.btn_prev_ep and L.btn_prev_ep.x or L.btn_skip_back.x
    local metadata_end = L.floating_transport and rx_cursor or left_transport_x - 20 * sc
    local metadata_y = rail_y
    if docked or (L.touch and H >= W) then
        metadata_y = docked and (H - W / aspect) / 2 - 34 * sc or seek_y - 48 * sc
        metadata_end = W - pad
    end
    L.metadata = { x = pad, y = metadata_y, max_w = math.max(0, metadata_end - pad) }
    L.bar_hit = { x = 0, y = L.gradient.y, w = W, h = H - L.gradient.y }
    state.live_tv.place_program(L, W, sc, pad, docked or (L.touch and H >= W))
    state.report_companion_metrics(L, W, H, sc)
end

-- Lucide Captions / CaptionsOff. The WebUI swaps to the slashed icon while
-- captions are disabled instead of leaving a static "CC" text glyph.
local function draw_captions_icon(ass, cx, cy, size, color, alpha, master_alpha, enabled)
    local hw = size * 0.40
    local hh = size * 0.30
    local t = math.max(1.4, size * 0.065)
    draw_rect(ass, cx - hw, cy - hh, cx + hw, cy - hh + t, color, alpha, master_alpha)
    draw_rect(ass, cx - hw, cy + hh - t, cx + hw, cy + hh, color, alpha, master_alpha)
    draw_rect(ass, cx - hw, cy - hh, cx - hw + t, cy + hh, color, alpha, master_alpha)
    draw_rect(ass, cx + hw - t, cy - hh, cx + hw, cy + hh, color, alpha, master_alpha)

    local line_y1 = cy - size * 0.08
    local line_y2 = cy + size * 0.12
    draw_rect(ass, cx - size * 0.24, line_y1 - t / 2,
        cx - size * 0.05, line_y1 + t / 2, color, alpha, master_alpha)
    draw_rect(ass, cx + size * 0.05, line_y1 - t / 2,
        cx + size * 0.24, line_y1 + t / 2, color, alpha, master_alpha)
    draw_rect(ass, cx - size * 0.24, line_y2 - t / 2,
        cx - size * 0.05, line_y2 + t / 2, color, alpha, master_alpha)
    draw_rect(ass, cx + size * 0.05, line_y2 - t / 2,
        cx + size * 0.24, line_y2 + t / 2, color, alpha, master_alpha)

    if not enabled then
        draw_diagonal_stroke(ass, cx - size * 0.46, cy - size * 0.44,
            cx + size * 0.46, cy + size * 0.44, t * 2.4,
            "000000", "30", master_alpha)
        draw_diagonal_stroke(ass, cx - size * 0.46, cy - size * 0.44,
            cx + size * 0.46, cy + size * 0.44, t,
            color, alpha, master_alpha)
    end
end

-- Lucide AudioLines: six vertical waveform strokes with rounded ends.
local function draw_audio_lines_icon(ass, cx, cy, size, color, alpha, master_alpha)
    local heights = { 0.20, 0.55, 0.82, 0.38, 0.65, 0.20 }
    local gap = size * 0.15
    local bar_w = math.max(1.4, size * 0.065)
    for index, height in ipairs(heights) do
        local x = cx + (index - 3.5) * gap
        local half_h = size * height / 2
        draw_rounded_rect(ass, x - bar_w / 2, cy - half_h,
            x + bar_w / 2, cy + half_h, bar_w / 2,
            color, alpha, master_alpha)
    end
end

-- Lucide ListVideo: three list strokes followed by the play wedge.
local function draw_chapters_icon(ass, cx, cy, size, color, alpha, master_alpha)
    local t = math.max(1.4, size * 0.065)
    local left = cx - size * 0.42
    local right = cx + size * 0.05
    for _, offset in ipairs({ -0.28, 0, 0.28 }) do
        local y = cy + size * offset
        draw_rounded_rect(ass, left, y - t / 2, right, y + t / 2,
            t / 2, color, alpha, master_alpha)
    end
    draw_play_icon(ass, cx + size * 0.27, cy + size * 0.14,
        size * 0.30, color, alpha, master_alpha)
end

-- Picture-in-picture icon — outlined display with a floating inset frame.
local function draw_pip_icon(ass, cx, cy, size, color, alpha, master_alpha)
    local hw = size * 0.36
    local hh = size * 0.28
    local t = math.max(size * 0.06, 2)
    draw_rect(ass, cx - hw, cy - hh, cx + hw, cy - hh + t, color, alpha, master_alpha)
    draw_rect(ass, cx - hw, cy + hh - t, cx + hw, cy + hh, color, alpha, master_alpha)
    draw_rect(ass, cx - hw, cy - hh, cx - hw + t, cy + hh, color, alpha, master_alpha)
    draw_rect(ass, cx + hw - t, cy - hh, cx + hw, cy + hh, color, alpha, master_alpha)
    draw_rect(ass,
        cx + size * 0.02, cy + size * 0.01,
        cx + hw - t, cy + hh - t,
        color, "40", master_alpha)
end

local chapter_thumbnail_hover_overlay_id = 63
local chapter_thumbnail_menu_overlay_first = 40
local chapter_thumbnail_menu_overlay_last = 51

local function remove_chapter_thumbnail_overlay(overlay_id)
    overlay_id = overlay_id or chapter_thumbnail_hover_overlay_id
    if not state.chapter_thumbnail_overlay_visible[overlay_id] then return end
    pcall(mp.command_native, { name = "overlay-remove", id = overlay_id })
    state.chapter_thumbnail_overlay_visible[overlay_id] = nil
    state.chapter_thumbnail_overlay_signature[overlay_id] = nil
end

local function remove_chapter_thumbnail_menu_overlays()
    for overlay_id = chapter_thumbnail_menu_overlay_first, chapter_thumbnail_menu_overlay_last do
        remove_chapter_thumbnail_overlay(overlay_id)
    end
end

local function request_chapter_thumbnail(chapter)
    local chapter_index = chapter and tonumber(chapter.index) or -1
    if chapter_index < 0 or not chapter.thumbnail_url or chapter.thumbnail_url == "" then return end
    if state.chapter_thumbnails[chapter_index] or state.chapter_thumbnail_requested[chapter_index] then return end
    state.chapter_thumbnail_requested[chapter_index] = true
    mp.commandv("script-message", "silo-chapter-thumbnail-request", tostring(chapter_index))
end

local function update_chapter_thumbnail_overlay(chapter, x, y, display_w, display_h, overlay_id)
    overlay_id = overlay_id or chapter_thumbnail_hover_overlay_id
    local chapter_index = chapter and tonumber(chapter.index) or -1
    local raw = state.chapter_thumbnails[chapter_index]
    if not raw or tonumber(raw.index) ~= chapter_index or not raw.file
        or tonumber(raw.width) <= 0 or tonumber(raw.height) <= 0
        or tonumber(raw.stride) <= 0 then
        remove_chapter_thumbnail_overlay(overlay_id)
        return false
    end

    local signature = table.concat({
        tostring(raw.index), tostring(math.floor(x)), tostring(math.floor(y)),
        tostring(math.floor(display_w)), tostring(math.floor(display_h)), tostring(raw.file)
    }, "|")
    if signature ~= state.chapter_thumbnail_overlay_signature[overlay_id] then
        local ok = pcall(mp.command_native, {
            name = "overlay-add",
            id = overlay_id,
            x = math.floor(x),
            y = math.floor(y),
            file = raw.file,
            offset = 0,
            fmt = "bgra",
            w = tonumber(raw.width),
            h = tonumber(raw.height),
            stride = tonumber(raw.stride),
            dw = math.floor(display_w),
            dh = math.floor(display_h),
        })
        if not ok then
            remove_chapter_thumbnail_overlay(overlay_id)
            return false
        end
        state.chapter_thumbnail_overlay_signature[overlay_id] = signature
    end
    state.chapter_thumbnail_overlay_visible[overlay_id] = true
    return true
end

--------------------------------------------------------------------------------
-- Seek-bar previews (trickplay)
--------------------------------------------------------------------------------
-- Official silo-server 3b2b32168 web/src/player/trickplay.ts: thumbnail i shows
-- what plays from i*interval_ms to (i+1)*interval_ms and sits on sheet
-- floor(i / (columns*rows)), left to right and top to bottom. The host reads
-- the manifest, downloads and decodes sheets and owns their files; this script
-- only reports the sheet under the pointer and maps one tile of a decoded
-- sheet with overlay-add offset/stride. Overlay ids: 30 loading cover, 31 next
-- episode still, 40-51 chapter menu, 62 seek preview, 63 chapter hover.
local trickplay = { overlay_id = 62 }

function trickplay.remove()
    if not state.seek_preview_overlay_signature then return end
    pcall(mp.command_native, { name = "overlay-remove", id = trickplay.overlay_id })
    state.seek_preview_overlay_signature = nil
    state.seek_preview_overlay_file = nil
end

-- Tells the host which sheet the pointer is over (-1: none). It loads that
-- sheet and the next one; nothing is fetched while nothing is hovered.
function trickplay.focus(sheet)
    local preview = state.seek_preview
    if not preview then
        state.seek_preview_focus = nil
        return
    end
    if (state.seek_preview_focus or -1) == sheet then return end
    state.seek_preview_focus = sheet
    mp.commandv("script-message", "silo-seek-preview-focus", preview.key, tostring(sheet))
end

function trickplay.tile(seconds)
    local preview = state.seek_preview
    seconds = tonumber(seconds)
    if not preview or not seconds or seconds ~= seconds or seconds == math.huge or seconds == -math.huge then
        return nil
    end
    local index = math.min(math.max(0, math.floor(seconds * 1000 / preview.interval_ms)), preview.count - 1)
    local per_sheet = preview.columns * preview.rows
    local sheet = math.floor(index / per_sheet)
    if sheet >= preview.sheets then return nil end
    local cell = index % per_sheet
    return { index = index, sheet = sheet, column = cell % preview.columns, row = math.floor(cell / preview.columns) }
end

-- The preview for a hovered or dragged time, with its decoded sheet; nil while
-- the sheet loads, when it failed, or when the time has no preview.
function trickplay.for_time(seconds)
    if state.playback_loading then return nil end
    local tile = trickplay.tile(seconds)
    if not tile then return nil end
    trickplay.focus(tile.sheet)
    tile.image = state.seek_preview_sheets[tile.sheet]
    return tile.image and tile or nil
end

-- Redrawing the same frame issues nothing; a moved pointer or another tile
-- replaces the bitmap in place with one overlay-add (no remove, no flicker).
function trickplay.draw(tile, x, y, display_w, display_h)
    local image = tile.image
    local offset = tile.row * image.tile_h * image.stride + tile.column * image.tile_w * 4
    local signature = table.concat({
        image.file, tostring(offset), tostring(math.floor(x)), tostring(math.floor(y)),
        tostring(math.floor(display_w)), tostring(math.floor(display_h))
    }, "|")
    if signature == state.seek_preview_overlay_signature then return true end
    local ok, result, err = pcall(mp.command_native, {
        name = "overlay-add",
        id = trickplay.overlay_id,
        x = math.floor(x),
        y = math.floor(y),
        file = image.file,
        offset = offset,
        fmt = "bgra",
        w = image.tile_w,
        h = image.tile_h,
        stride = image.stride,
        dw = math.floor(display_w),
        dh = math.floor(display_h),
    })
    if not ok or (result == nil and err ~= nil) then
        trickplay.remove()
        return false
    end
    state.seek_preview_overlay_signature = signature
    state.seek_preview_overlay_file = image.file
    return true
end

-- The preview image height at a tooltip width: the thumbnail's aspect ratio.
function trickplay.image_height(tooltip_w)
    local preview = state.seek_preview
    return math.floor(tooltip_w * preview.height / preview.width)
end

--------------------------------------------------------------------------------
-- Render the OSC
--------------------------------------------------------------------------------

local capitalize

-- Each overlay update is a synchronous osd-overlay command that marks the OSD
-- changed. The tick redraws 30 times per second, so skip updates whose
-- content and resolution are identical to what mpv already shows.
local function set_osc_overlay(data, res_x, res_y)
    local overlay = state.osc_overlay
    if not overlay then return end
    if overlay.data == data and overlay.res_x == res_x and overlay.res_y == res_y
        and overlay.z == 50 and state.osc_overlay_shown then
        return
    end
    overlay.data = data
    overlay.res_x = res_x
    overlay.res_y = res_y
    overlay.z = 50
    overlay:update()
    state.osc_overlay_shown = true
end

-- One transient feedback policy for the real HUD. Menus own their input;
-- stale pointer coordinates beneath them must not light up another control.
local function hud_control_enabled(name)
    name = tostring(name or ""):gsub("^overflow_", "")
    if state.live_tv.on or name:sub(1, 8) == "btn_live" then return state.live_tv.enabled(name) end
    local party = state.watch_party
    if party and name == "btn_play" and party.can_control_transport == false then return false end
    if party and (name == "btn_skip_back" or name == "btn_skip_fwd") and party.can_seek == false then return false end
    if name == "btn_audio" then return #state.audio_tracks > 1 end
    if name == "btn_chapters" then return #state.chapters > 0 end
    if name == "btn_report" then return state.report_available == true end
    return true
end

local function hud_input_available()
    return not (state.osc_disabled or state.current_alpha < 0.1 or state.playback_failure_visible
        or state.native_menu_request or native_dialog_active()
        or state.subtitle_menu_visible or state.audio_menu_visible or state.quality_menu_visible
        or state.chapter_menu_visible or state.compact_menu_visible
        or state.dragging_seek or state.dragging_volume or state.marker_edge_drag)
end

-- Share the open pill's visible bounds between painting and pointer routing.
local function open_volume_pill(L)
    local pop = L.volume_pop
    if not pop then return nil end
    local dragging = state.dragging_volume
    local focused = state.controller_focus_name == "btn_volume" or state.controller_focus_name == "volume_slider"
    if not dragging and not (hud_input_available() and (state.mouse_in_window or focused)) then return nil end

    local sc = ui_scale()
    local x, w = pop.x - math.floor(14 * sc), pop.w + math.floor(28 * sc)
    local hover_top = pop.cy - math.floor(22 * sc)
    local mx, my = state.mouse_x, state.mouse_y
    if dragging or focused or point_in_rect(mx, my, L.btn_volume)
        or (mx >= x and mx <= x + w and my >= hover_top and my <= hover_top + math.floor(44 * sc)) then
        local half_h = math.floor(16 * sc)
        return { x = x, y = pop.cy - half_h, w = w, h = 2 * half_h }
    end
end

function state.volume_slider_rect(bar)
    if not bar then return nil end
    local half = 22 * ui_scale()
    return { x = bar.x, y = bar.cy - half, w = bar.w, h = 2 * half }
end

local function hud_interaction(name, rect)
    if not rect or not hud_control_enabled(name) then return "disabled" end
    if not hud_input_available() then return "normal" end
    local under_pointer = state.mouse_in_window and point_in_rect(state.mouse_x, state.mouse_y, rect)
    if state.pressed_control then
        return state.pressed_control == name and under_pointer and "pressed" or "normal"
    end
    if under_pointer then return "hover" end
    return state.controller_focus_name == name and "focused" or "normal"
end

-- player-hud.css button surfaces. `backdrop` is .hud-glass-btn: a dark glass
-- pill (rgb(20 20 24 / 0.62), rgb(40 40 46 / 0.78) under the pointer) with a
-- hairline edge. Without it this is .hud-icon-btn: nothing at rest and a 10%
-- white wash under the pointer or while its panel is open (`expanded`).
local function draw_hud_surface(ass, name, rect, master_alpha, backdrop, expanded)
    local interaction = hud_interaction(name, rect)
    local lit = interaction == "pressed" or interaction == "hover" or interaction == "focused"
    -- :active scales the button to about 95%; a held press is drawn that much smaller.
    local inset = interaction == "pressed" and math.max(1, math.floor(rect.h * 0.03 + 0.5)) or 0
    local x1, y1, x2, y2 = rect.x + inset, rect.y + inset, rect.x + rect.w - inset, rect.y + rect.h - inset
    if backdrop then
        draw_rounded_rect(ass, x1 - 1, y1 - 1, x2 + 1, y2 + 1,
            -- The glass darkens little over a bright frame, so the hairline also brightens under the pointer.
            (y2 - y1) / 2 + 1, "FFFFFF", lit and "B3" or "E1", master_alpha)
        draw_rounded_rect(ass, x1, y1, x2, y2,
            (y2 - y1) / 2, lit and "2E2828" or "181414", lit and "38" or "61", master_alpha)
    elseif lit or expanded then
        draw_rounded_rect(ass, x1, y1, x2, y2,
            (y2 - y1) / 2, "FFFFFF", "E6", master_alpha)
    end
end

-- A vertical scrim through eased stops ({ position 0..1 from the top, alpha }),
-- so the dark lands where the text is without a visible band.
local function draw_scrim(ass, x1, y1, x2, y2, stops, master_alpha, steps_per_stop)
    local height = y2 - y1
    for index = 1, #stops - 1 do
        local from, to = stops[index], stops[index + 1]
        draw_gradient(ass, x1, y1 + height * from[1], x2, y1 + height * to[1],
            "000000", from[2], to[2], master_alpha, steps_per_stop or 5)
    end
end

-- Lucide Sparkles in its 24-unit box: the four-pointed star and its small ring as strokes, the plus as fills.
do
    local star, ring = {}, {}
    local function add(list, command, x, y) list[#list + 1] = { command, x, y } end
    local quarter = { { -0.779, -10.266 }, { 0.779, -10.266 }, { 0.983, -9.186 }, { 2.034, -3.628 },
        { 2.164, -2.940 }, { 2.940, -2.164 }, { 3.628, -2.034 }, { 9.186, -0.983 } }
    local commands = { "b", "", "", "l", "b", "", "", "l" }
    add(star, "m", 12 - 0.983, 12 - 9.186)
    for turn = 0, 3 do
        for index, point in ipairs(quarter) do
            local x, y = point[1], point[2]
            for _ = 1, turn do x, y = -y, x end
            add(star, commands[index], 12 + x, 12 + y)
        end
    end
    local k = 2 * 0.5523
    add(ring, "m", 4, 18)
    for _, point in ipairs({ { "b", 4 + k, 18 }, { "", 6, 20 - k }, { "", 6, 20 }, { "b", 6, 20 + k }, { "", 4 + k, 22 }, { "", 4, 22 },
        { "b", 4 - k, 22 }, { "", 2, 20 + k }, { "", 2, 20 }, { "b", 2, 20 - k }, { "", 4 - k, 18 }, { "", 4, 18 } }) do
        add(ring, point[1], point[2], point[3])
    end
    config.sparkles = { star, ring }
end

function state.draw_sparkles_icon(ass, cx, cy, size, color, alpha, master_alpha, stroke)
    local unit = size / 24
    stroke = stroke or 1.75
    local a = blend_alpha(alpha, master_alpha)
    local function at(x, y)
        return string.format("%d %d", math.floor(8 * (cx + (x - 12) * unit) + 0.5), math.floor(8 * (cy + (y - 12) * unit) + 0.5))
    end
    for _, shape in ipairs(config.sparkles) do
        local path = {}
        for _, step in ipairs(shape) do
            if step[1] ~= "" then path[#path + 1] = step[1] end
            path[#path + 1] = at(step[2], step[3])
        end
        ass:new_event()
        ass:pos(0, 0)
        ass:append(string.format("{\\an7\\bord%.2f\\shad0\\1a&HFF&\\3c&H%s&\\3a&H%s&\\p4}%s{\\p0}",
            stroke * unit / 2, color, a, table.concat(path, " ")))
    end
    local half = stroke / 2
    local bars = {}
    for _, bar in ipairs({ { 20 - half, 2 - half, 20 + half, 6 + half }, { 18 - half, 4 - half, 22 + half, 4 + half } }) do
        bars[#bars + 1] = "m " .. at(bar[1], bar[2]) .. " l " .. at(bar[3], bar[2]) .. " " .. at(bar[3], bar[4]) .. " " .. at(bar[1], bar[4])
    end
    -- Two events, so that the crossing is not cut out of the plus.
    for _, bar in ipairs(bars) do
        ass:new_event()
        ass:pos(0, 0)
        ass:append(string.format("{\\an7\\bord0\\shad0%s%s\\p4}%s{\\p0}", ass_color(color), ass_alpha(a), bar))
    end
end

-- .hud-back-chip: one glass pill of two buttons, "Back to S1 . E3 . 12:34" and a dismiss.
function state.draw_back_pill(ass, L, master_alpha, sc)
    local pill = L.back_pill
    if not pill then return end
    draw_rounded_rect(ass, pill.x - 1, pill.y - 1, pill.x + pill.w + 1, pill.y + pill.h + 1, pill.h / 2 + 1, "FFFFFF", "E1", master_alpha)
    draw_rounded_rect(ass, pill.x, pill.y, pill.x + pill.w, pill.y + pill.h, pill.h / 2, "181414", "61", master_alpha)
    draw_hud_surface(ass, "btn_back", L.btn_back, master_alpha, false)
    draw_hud_surface(ass, "btn_back_x", L.btn_back_x, master_alpha, false)
    -- Lucide ArrowLeft.
    local x, cy = pill.x + math.floor(24 * sc), pill.cy
    local u, thickness = 20 * sc / 24, math.max(1.5, 1.9 * 20 * sc / 24)
    draw_rect(ass, x - 7 * u, cy - thickness / 2, x + 7 * u, cy + thickness / 2, config.text_color, "00", master_alpha)
    draw_diagonal_stroke(ass, x - 7 * u, cy, x, cy - 7 * u, thickness, config.text_color, "00", master_alpha)
    draw_diagonal_stroke(ass, x - 7 * u, cy, x, cy + 7 * u, thickness, config.text_color, "00", master_alpha)
    local text_x, size = pill.x + math.floor(42 * sc), math.floor(14 * sc)
    local label = pill.whole and state.companion.back or truncate_display_text(state.companion.back, L.btn_back_x.x - text_x, size)
    draw_text(ass, text_x, cy, ass_escape_text(label),
        size, config.text_color, "00", master_alpha, 4, nil, true, bolder_weight.label)
    -- Lucide X, in the arrow's own stroke.
    local close_x, reach = L.btn_back_x.cx, 6 * u
    draw_diagonal_stroke(ass, close_x - reach, cy - reach, close_x + reach, cy + reach, thickness, config.text_color, "00", master_alpha)
    draw_diagonal_stroke(ass, close_x - reach, cy + reach, close_x + reach, cy - reach, thickness, config.text_color, "00", master_alpha)
end

-- A skip pill, a failure or a cover holds the viewer's attention: the chip waits.
function state.companion_chip_rect()
    if not state.companion or not state.companion.chip or state.osc_disabled or state.idle or state.skip_visible
        or state.next_ep_visible or state.next_ep_countdown_active or state.playback_failure_visible
        or state.party_countdown or state.playback_loading or state.post_roll_active then return nil end
    compute_layout()
    return state.layout.btn_chip
end

-- The start chip has its own overlay: it does not fade with the controls.
function state.render_companion_chip()
    local rect = state.companion_chip_rect()
    local lit = rect and hud_interaction("btn_chip", rect) or ""
    local key = rect and table.concat({ state.companion_key, state.osd_width, state.osd_height, rect.x, rect.y, lit,
        tostring(state.strong_text), tostring(state.hud_font_scale) }, "|") or ""
    if key == state.companion_chip_key then return end
    state.companion_chip_key = key
    local ass = assdraw.ass_new()
    if rect then
        local sc = ui_scale()
        draw_hud_surface(ass, "btn_chip", rect, 1, true)
        state.draw_sparkles_icon(ass, rect.x + math.floor(24 * sc), rect.cy, math.floor(20 * sc), config.text_color, "00", 1, 1.9)
        state.chip_label(ass, rect.x + math.floor(42 * sc), rect.cy, rect.parts, sc)
    end
    if not state.companion_chip_overlay then
        if not rect then return end
        state.companion_chip_overlay = mp.create_osd_overlay("ass-events")
    end
    local overlay = state.companion_chip_overlay
    overlay.data, overlay.res_x, overlay.res_y, overlay.z = ass.text, state.osd_width, state.osd_height, 54
    overlay:update()
end

function state.point_on_companion_chip(mx, my)
    local rect = state.companion_chip_rect()
    return rect ~= nil and point_in_rect(mx, my, rect)
end

function state.point_on_back_pill(mx, my)
    local pill = state.layout.back_pill
    return pill ~= nil and point_in_rect(mx, my, pill)
end

-- The host decides what each of these does; `keyboard` says where the focus returns to later.
function state.companion_action(name, keyboard)
    local message = ({ btn_companion = "silo-companion-toggle", btn_chip = "silo-companion-chip",
        btn_back = "silo-companion-back", btn_back_x = "silo-companion-back-dismiss" })[name]
    if not message then return false end
    mp.commandv("script-message", message, keyboard and "true" or "false")
    return true
end

local function render_osc()
    local countdown = state.party_countdown
    if countdown then
        local ass = assdraw.ass_new()
        local w, h = state.osd_width, state.osd_height
        if w < 1 or h < 1 then return end
        local scale = math.min(ui_scale(), w / 490, h / 250)
        local x, y = w * .08, h * .35
        local width = math.min(w * .84, 550 * scale)
        draw_rect(ass, 0, 0, w, h, "15160D", "00", 1)
        local function line(text, offset, size, color)
            draw_text(ass, x, y + offset * scale,
                ass_escape_text(truncate_display_text(text, w - x * 2, size * scale)),
                math.floor(size * scale), color, "00", 1, 4)
        end
        line(countdown.heading, 0, 14, "BCCFC7")
        line(countdown.title, 39, 32, "FFFFFF")
        line(countdown.status .. "  ·  " .. countdown.readiness, 82, 16, "DDE9E3")
        draw_rect(ass, x, y + 103 * scale, x + width, y + 107 * scale, "505957", "00", 1)
        draw_rect(ass, x, y + 103 * scale, x + width * countdown.fraction, y + 107 * scale, "A4E5A8", "00", 1)
        state.party_countdown_actions = {}
        for _, item in ipairs({{"play_now", countdown.play, countdown.can_play}, {"cancel", countdown.cancel, true},
            {"change", countdown.change, true}, {"back", countdown.back, true}}) do
            if type(item[2]) == "string" then
                local rect = {x = x, y = y + 124 * scale, w = width / 3 - 5 * scale, h = 44 * scale}
                local hover = point_in_rect(state.mouse_x, state.mouse_y, rect)
                    or state.party_countdown_focus == item[1]
                draw_rounded_rect(ass, rect.x, rect.y, rect.x + rect.w, rect.y + rect.h, 6 * scale,
                    hover and item[3] and "626D65" or "354038", "00", 1)
                draw_text(ass, rect.x + rect.w / 2, rect.y + rect.h / 2,
                    ass_escape_text(truncate_display_text(item[2], rect.w - 8 * scale, 15 * scale)),
                    math.floor(15 * scale), "FFFFFF", item[3] and "00" or "77", 1, 5)
                if item[3] then
                    rect.id = item[1]
                    rect.action = "countdown:" .. item[1] .. ":" .. countdown.id
                    table.insert(state.party_countdown_actions, rect)
                end
                x = x + rect.w + 5 * scale
            end
        end
        set_osc_overlay(ass.text, w, h)
        return
    end
    state.live_tv.screen_logo.tend()
    if state.live_tv.on then return state.live_tv.render() end
    state.live_tv.tend_program()
    if state.live_tv.list_open() or state.current_alpha <= 0.01 then
        remove_chapter_thumbnail_overlay()
        remove_chapter_thumbnail_menu_overlays()
        trickplay.remove()
        trickplay.focus(-1)
        state.watch_party_actions = {}
        if state.osc_overlay then
            set_osc_overlay("", state.osc_overlay.res_x, state.osc_overlay.res_y)
        end
        return
    end

    compute_layout()

    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height
    local L = state.layout
    local ma = state.current_alpha * state.live_tv.uncovered()  -- master alpha

    local sc = ui_scale()

    -- 1a. .hud-scrim-top: max(8rem, 18%) tall; 66% black at the edge, 42% at
    -- 35%, 16% at 70%, clear at the bottom.
    local top_gh = math.max(math.floor(128 * sc), math.floor(H * 0.18))
    draw_scrim(ass, 0, 0, W, top_gh,
        { { 0, "57" }, { 0.35, "94" }, { 0.70, "D6" }, { 1, "FF" } }, ma, 10)

    if not state.live_tv.program and not (L.touch and state.native_menu_request) then
        local bm = L.btn_minimize
        draw_hud_surface(ass, "btn_minimize", bm, ma, true)
        draw_minimize_chevron_icon(ass, bm.cx, bm.cy,
            math.floor(20 * sc), config.text_color, "00", ma)

        -- .hud-glass-btn--text: icon 0.875rem in, label 0.5rem after it, 0.875rem semibold.
        local be = L.btn_exit
        draw_hud_surface(ass, "btn_exit", be, ma, true)
        draw_exit_icon(ass, be.x + math.floor(24 * sc), be.cy,
            math.floor(22 * sc), config.text_color, "00", ma)
        draw_text(ass, be.x + math.floor(42 * sc), be.cy, ass_escape_text(T("web.player.exit")),
            math.floor(14 * sc), config.text_color, "00", ma, 4, nil, true, bolder_weight.label)
        state.draw_back_pill(ass, L, ma, sc)
    end

    -- 1b. .hud-scrim-bottom: max(17rem, 46%) tall, eased from clear at its
    -- top to 92% black at the frame edge. There is intentionally no solid bar.
    local bottom_gh = math.max(math.floor(272 * sc), math.floor(H * 0.46))
    draw_scrim(ass, 0, H - bottom_gh, W, H,
        { { 0, "FF" }, { 0.08, "F5" }, { 0.20, "DE" }, { 0.36, "B3" }, { 0.52, "75" },
          { 0.68, "42" }, { 0.84, "24" }, { 1, "14" } }, ma, 12)
    state.live_tv.draw_program(ass, L, W, sc, ma)

    -- 3. Seek bar
    state.live_tv.limit_drag()
    local seek_ratio = 0
    if state.duration > 0 then
        if state.dragging_seek then
            seek_ratio = state.seek_drag_pos
        else
            seek_ratio = display_time_pos() / state.duration
        end
    end
    seek_ratio = clamp(seek_ratio, 0, 1)

    local pill = open_volume_pill(L)
    L.volume_bar = L.volume_inline or (pill and L.volume_pop)
    local sb = L.seek_bar
    local seek_draw_y = sb.draw_y
    L.volume_slider = state.volume_slider_rect(L.volume_bar)
    local mx, my = state.mouse_x, state.mouse_y
    local is_seek_hover = state.mouse_in_bar and not state.dragging_volume and not state.marker_edge_drag and
        point_in_rect(mx, my, sb) and not (pill and point_in_rect(mx, my, pill))
        and not (L.volume_slider and point_in_rect(mx, my, L.volume_slider))
    local current_seek_h = math.max(2, math.floor(
        ((is_seek_hover or state.marker_edit) and config.seek_hover_height or config.seek_height) * sc))

    state.seek_segments = {}
    local cuts = {sb.x1}
    for _, chapter in ipairs(state.chapters or {}) do
        local t = tonumber(chapter.start_seconds) or 0
        -- While markers are edited the bar is whole: their regions stand out of it.
        if not state.marker_edit and W >= 640 * sc and t > state.duration * .005 and t < state.duration * .995 then
            table.insert(cuts, sb.x1 + (sb.x2 - sb.x1) * t / state.duration)
        end
    end
    table.sort(cuts)
    table.insert(cuts, sb.x2)
    local gap = math.max(1, math.floor(2 * sc))
    for i = 1, #cuts - 1 do
        local x1 = cuts[i] + (i > 1 and gap / 2 or 0)
        local x2 = cuts[i + 1] - (i < #cuts - 1 and gap / 2 or 0)
        if x2 > x1 then table.insert(state.seek_segments, {x1=x1, x2=x2}) end
    end
    local function draw_seek_fill(x1, x2, height, color, alpha)
        for _, segment in ipairs(state.seek_segments) do
            local left, right = math.max(x1, segment.x1), math.min(x2, segment.x2)
            if right > left then
                draw_rounded_rect(ass, left, seek_draw_y-height/2, right, seek_draw_y+height/2,
                    math.min(height/2,(right-left)/2),color,alpha,ma)
            end
        end
    end

    -- .hud-track-base: 26% white
    draw_seek_fill(sb.x1, sb.x2, current_seek_h, config.seek_bg_color, "BD")

    -- Buffered range
    local cache_state = state.demuxer_cache
    if cache_state and state.duration > 0 then
        local ranges = cache_state["seekable-ranges"]
        if ranges then
            for _, range in ipairs(ranges) do
                local rs = clamp((range["start"] + state.timeline_offset) / state.duration, 0, 1)
                local re = clamp((range["end"] + state.timeline_offset) / state.duration, 0, 1)
                local bx1 = sb.x1 + (sb.x2 - sb.x1) * rs
                local bx2 = sb.x1 + (sb.x2 - sb.x1) * re
                if bx2 > bx1 + 1 then
                    -- .hud-track-buffered: 42% white, over the 26% base
                    draw_seek_fill(bx1, bx2, current_seek_h, config.seek_buffered_color, "94")
                end
            end
        end
    end

    -- Lamp-lit played fill. Chapter gaps below cut every layer of the rail,
    -- while sb remains one continuous seek/hover target (including the gaps).
    local progress_x = sb.x1 + (sb.x2 - sb.x1) * seek_ratio
    if progress_x > sb.x1 + 1 then
        draw_seek_fill(sb.x1, progress_x, current_seek_h, config.accent_color, "00")
    end

    -- Marker regions sit over the played fill (official SeekBar.tsx), so one stays
    -- visible across the part already played. Hovering a region brightens it and adds a fine white outline.
    local hover_time = nil
    local hover_marker = nil
    if is_seek_hover and state.duration > 0 then
        local hover_ratio = clamp((state.mouse_x - sb.x1) / (sb.x2 - sb.x1), 0, 1)
        hover_time = hover_ratio * state.duration
        hover_marker = marker_at_time(hover_time)
    end
    local function draw_marker_region(start_seconds, end_seconds, color, alpha, is_hovered)
        if state.duration <= 0 or not start_seconds or not end_seconds
            or end_seconds <= start_seconds then return end
        local rx1 = sb.x1 + (sb.x2 - sb.x1) * clamp(start_seconds / state.duration, 0, 1)
        local rx2 = sb.x1 + (sb.x2 - sb.x1) * clamp(end_seconds / state.duration, 0, 1)
        if rx2 > rx1 + 1 then
            local region_h = is_hovered and math.max(current_seek_h, math.floor(8 * sc)) or current_seek_h
            if is_hovered then
                draw_seek_fill(rx1 - 1, rx2 + 1, region_h + 2, config.text_color, "70")
            end
            draw_seek_fill(rx1, rx2, region_h, color, is_hovered and "40" or alpha)
        end
    end
    each_marker_range(function(marker, marker_start, marker_end)
        if state.marker_edit then return state.draw_marker_draft(ass, marker, marker_start, marker_end, seek_draw_y, sc, ma) end
        draw_marker_region(marker_start, marker_end, marker.color, "8C",
            hover_marker and hover_marker.label == marker.label and hover_marker.start == marker_start)
    end)

    state.live_tv.draw_edge(ass, sb, seek_draw_y, current_seek_h, sc, ma)

    -- .hud-hover-line: a short paper line where the pointer would seek to.
    if is_seek_hover and not state.dragging_seek then
        local line_x = clamp(state.mouse_x, sb.x1, sb.x2)
        local half_h = math.floor(9 * sc)
        draw_rounded_rect(ass, line_x - sc - 1, seek_draw_y - half_h - 1, line_x + sc + 1, seek_draw_y + half_h + 1,
            sc + 1, "000000", "A6", ma)
        draw_rounded_rect(ass, line_x - sc, seek_draw_y - half_h, line_x + sc, seek_draw_y + half_h,
            sc, config.text_color, "00", ma)
    end

    if state.marker_edit then state.draw_marker_handles(ass, seek_draw_y, sc, ma) end

    -- .hud-thumb: a 1rem paper disc with a soft dark ring, always on the bar;
    -- it grows a tenth under the pointer.
    local thumb_r = config.seek_thumb_radius * sc * ((is_seek_hover or state.dragging_seek) and 1.1 or 1)
    draw_circle(ass, progress_x, seek_draw_y, thumb_r + math.floor(3 * sc), "000000", "B8", ma)
    draw_circle(ass, progress_x, seek_draw_y, thumb_r, config.text_color, "00", ma)

    -- Seek hover tooltip
    local seek_preview_drawn = false
    if is_seek_hover and not state.dragging_seek and state.duration > 0 then
        local hover_chapter = chapter_at_time(hover_time)
        -- A loaded seek preview takes the image area (official SeekBar: the
        -- preview, else the chapter image); without one the tooltip is unchanged.
        local hover_preview = trickplay.for_time(hover_time)
        local rich = hover_preview ~= nil or hover_chapter ~= nil or hover_marker ~= nil
        local tooltip_w = rich and math.floor(176 * sc) or math.floor(60 * sc)
        local tooltip_x = clamp(state.mouse_x, sb.x1 + tooltip_w / 2, sb.x2 - tooltip_w / 2)
        local tooltip_bottom = seek_draw_y - math.floor(12 * sc)
        -- A preview alone has only the time under it, one line as official.
        local content_h = (hover_chapter or hover_marker) and math.floor(56 * sc) or math.floor(28 * sc)
        local image_h = hover_preview and trickplay.image_height(tooltip_w)
            or (hover_chapter and math.floor(99 * sc) or 0)
        local tooltip_top = tooltip_bottom - content_h - image_h

        draw_rounded_rect(ass,
            tooltip_x - tooltip_w / 2, tooltip_top,
            tooltip_x + tooltip_w / 2, tooltip_bottom,
            math.floor(8 * sc), "171717", "0D", ma)

        if hover_preview then
            remove_chapter_thumbnail_overlay()
            local image_x = tooltip_x - tooltip_w / 2
            seek_preview_drawn = trickplay.draw(hover_preview, image_x, tooltip_top, tooltip_w, image_h)
            if not seek_preview_drawn then
                -- The official preview box is black until its sheet paints.
                draw_rect(ass, image_x, tooltip_top, image_x + tooltip_w, tooltip_top + image_h, "000000", "00", ma)
            end
        elseif hover_chapter then
            request_chapter_thumbnail(hover_chapter)

            local image_x = tooltip_x - tooltip_w / 2
            if not update_chapter_thumbnail_overlay(
                hover_chapter, image_x, tooltip_top, tooltip_w, image_h) then
                -- Same 16:9 placeholder used by the WebUI while no generated
                -- chapter thumbnail exists or while the native bitmap loads.
                draw_rect(ass, image_x, tooltip_top,
                    image_x + tooltip_w, tooltip_top + image_h,
                    "242424", "08", ma)
                -- Native-only placeholder caption: the catalog has no
                -- desktop chapter-preview placeholder text.
                draw_text(ass, tooltip_x, tooltip_top + image_h / 2,
                    "CHAPTER", math.floor(10 * sc), config.text_color, "D6", ma,
                    5, nil, true, bolder_weight.badge)
            end
        else
            remove_chapter_thumbnail_overlay()
        end

        local text_left = tooltip_x - tooltip_w / 2 + math.floor(10 * sc)
        local cursor_y = tooltip_top + image_h + math.floor(13 * sc)
        if hover_marker then
            draw_circle(ass, text_left + math.floor(3 * sc), cursor_y,
                math.max(2, math.floor(3 * sc)), hover_marker.color, "00", ma)
            draw_text(ass, text_left + math.floor(11 * sc), cursor_y,
                ass_escape_text(T("web.markers.kind." .. tostring(hover_marker.key))), math.floor(11 * sc),
                config.text_color, "00", ma, 4, nil, true, bolder_weight.label)
            draw_text(ass, tooltip_x + tooltip_w / 2 - math.floor(10 * sc), cursor_y,
                format_time(hover_marker.start) .. "-" .. format_time(hover_marker.finish),
                math.floor(10 * sc), config.text_color, "73", ma, 6, "Consolas", false, bolder_weight.label)
            cursor_y = cursor_y + math.floor(16 * sc)
        end

        draw_text(ass, text_left, cursor_y, format_time(hover_time),
            math.floor(12 * sc), config.text_color, "00", ma, 4, "Consolas", true, bolder_weight.label)
        if hover_chapter then
            draw_text(ass, text_left, cursor_y + math.floor(16 * sc),
                ass_escape_text(hover_chapter.title or TF("web.audiobooks.chapter.fallbackTitle", { number = tostring(hover_chapter.index or "") })),
                math.floor(11 * sc), config.text_color, "73", ma, 4, nil, false, bolder_weight.secondary)
        end

        -- Small downward caret centered over the seek rail.
        local caret = math.floor(6 * sc)
        local a = blend_alpha("0D", ma)
        ass:new_event()
        ass:pos(0, 0)
        ass:append(string.format(
            "{\\an7\\bord0\\shad0%s%s\\p1}m %d %d l %d %d %d %d{\\p0}",
            ass_color("171717"), ass_alpha(a),
            math.floor(tooltip_x - caret), math.floor(tooltip_bottom),
            math.floor(tooltip_x + caret), math.floor(tooltip_bottom),
            math.floor(tooltip_x), math.floor(tooltip_bottom + caret)))
    else
        remove_chapter_thumbnail_overlay()
    end

    if state.marker_edge_drag then state.draw_marker_time(ass, sb, sc, ma) end

    -- Seek drag tooltip (follows thumb during drag)
    if state.dragging_seek and state.duration > 0 then
        local drag_time = state.seek_drag_pos * state.duration
        local tooltip_text = format_time(drag_time)
        local tooltip_x = clamp(progress_x, sb.x1 + 30, sb.x2 - 30)
        local tooltip_y = seek_draw_y - 24

        local tw = #tooltip_text * 8 + 16
        draw_rounded_rect(ass,
            tooltip_x - tw / 2, tooltip_y - 13,
            tooltip_x + tw / 2, tooltip_y + 13,
            6,
            config.bar_bg_color, "90", ma)
        draw_text(ass, tooltip_x, tooltip_y, tooltip_text,
            14, config.accent_color, "00", ma, 5, nil, false, bolder_weight.label)

        -- Scrubbing shows the preview above the time, as hovering does
        -- (official SeekBar previews the drag position).
        local drag_preview = trickplay.for_time(drag_time)
        if drag_preview then
            local preview_w = math.floor(176 * sc)
            local preview_h = trickplay.image_height(preview_w)
            local preview_x = clamp(progress_x, sb.x1 + preview_w / 2, sb.x2 - preview_w / 2) - preview_w / 2
            local preview_bottom = tooltip_y - 13 - math.floor(6 * sc)
            draw_rect(ass, preview_x - 1, preview_bottom - preview_h - 1,
                preview_x + preview_w + 1, preview_bottom + 1, "171717", "0D", ma)
            seek_preview_drawn = trickplay.draw(drag_preview,
                preview_x, preview_bottom - preview_h, preview_w, preview_h)
        end
    end
    if not seek_preview_drawn then trickplay.remove() end
    if not (is_seek_hover or state.dragging_seek) or state.duration <= 0 then
        trickplay.focus(-1)
    end

    -- 4. Title block (#3993 TitleBlock): the title, then "S1:E2 · chapter",
    -- then on full rails "10:00 / 41:42 · Ends 2:38 AM". Compact rails flank
    -- the bar with elapsed and remaining and add the end time to the meta.
    local md = L.metadata
    local text_sc = metadata_scale()
    local title_font_size = math.floor((L.compact and 20 or config.font_size_title) * text_sc)
    local meta_font_size = math.floor(config.font_size_subtitle * text_sc)
    local time_font_size = math.floor(config.font_size_time * text_sc)
    -- The finish time follows the bar while it is dragged.
    local clock_position = (state.dragging_seek and state.duration > 0)
        and state.seek_drag_pos * state.duration or display_time_pos()
    local ends = end_time_label(clock_position)
    local meta_parts = {}
    -- A channel's own head says what is playing: the block keeps the times.
    local of_channel = state.live_tv.program ~= nil
    if not of_channel and state.content_subtitle ~= "" then table.insert(meta_parts, state.content_subtitle) end
    if not of_channel and #(state.chapters or {}) > 1 then
        local playing_chapter = chapter_at_time(display_time_pos())
        local chapter_title = playing_chapter and tostring(playing_chapter.title or "") or ""
        if chapter_title ~= "" then table.insert(meta_parts, chapter_title) end
    end
    if L.compact and ends then table.insert(meta_parts, ends) end
    local meta_text = table.concat(meta_parts, "\xe2\x80\x82\xc2\xb7\xe2\x80\x82")
    local block = {}
    if not of_channel and state.content_title ~= "" then table.insert(block, "title") end
    if meta_text ~= "" then table.insert(block, "meta") end
    if not L.compact then table.insert(block, "times") end
    -- .hud-title (1.125rem, 650) over .hud-meta lines (0.8125rem, ash), 0.25rem apart.
    local line_gap = math.floor(22 * text_sc)
    local first_line_y = md.y - (#block - 1) * line_gap / 2
    if md.max_w > math.floor(24 * sc) then
        for index, kind in ipairs(block) do
            local line_y = first_line_y + (index - 1) * line_gap
            if kind == "title" then
                draw_text(ass, md.x, line_y, ass_escape_text(truncate_display_text(state.content_title, md.max_w, title_font_size)),
                    title_font_size, config.text_color, "00", ma, 4, nil, true, bolder_weight.emphasis)
            elseif kind == "meta" then
                draw_text(ass, md.x, line_y, ass_escape_text(truncate_display_text(meta_text, md.max_w, meta_font_size)),
                    meta_font_size, config.dim_text_color, "00", ma, 4, nil, false, bolder_weight.secondary)
            else
                -- Elapsed always; "/ length" once the length is known; then
                -- the finish time, all one grey line in the interface font.
                local times = format_time(display_time_pos())
                if state.duration > 0 then times = times .. " / " .. format_time(state.duration) end
                if ends then times = times .. "  \xc2\xb7  " .. ends end
                draw_text(ass, md.x, line_y, ass_escape_text(truncate_display_text(times, md.max_w, time_font_size)),
                    time_font_size, config.dim_text_color, "00", ma, 4, nil, false, bolder_weight.label)
            end
        end
    end
    -- .hud-time beside a compact bar: 0.8125rem, 600, paper.
    if L.time_elapsed then
        draw_text(ass, L.time_elapsed.x + L.time_elapsed.w, seek_draw_y, format_time(display_time_pos()),
            time_font_size, config.text_color, "00", ma, 6, nil, true, bolder_weight.label)
        if L.time_remaining and state.duration > 0 then
            draw_text(ass, L.time_remaining.x, seek_draw_y,
                "-" .. format_time(math.max(0, state.duration - display_time_pos())),
                time_font_size, config.text_color, "00", ma, 4, nil, true, bolder_weight.label)
        end
    end

    -- 5. Center transport cluster: .hud-glass-btn discs (dark glass with a
    -- hairline edge, lighter under the pointer, a touch smaller when pressed)
    -- around the paper play disc.
    local function draw_secondary_disc(name, rect)
        local interaction = hud_interaction(name, rect)
        local hovered = interaction == "hover" or interaction == "focused"
        local pressed = interaction == "pressed"
        local scale = pressed and 0.95 or 1.0
        local radius = rect.w / 2 * scale
        draw_circle(ass, rect.cx, rect.cy, radius, "FFFFFF", (hovered or pressed) and "B3" or "E1", ma)
        draw_circle(ass, rect.cx, rect.cy, radius - math.max(1, sc),
            (hovered or pressed) and "2E2828" or "181414", (hovered or pressed) and "38" or "61", ma)
        return scale
    end

    local bsb = L.btn_skip_back
    local skip_back_scale = draw_secondary_disc("btn_skip_back", bsb)
    draw_skip_back_icon(ass, bsb.cx, bsb.cy,
        bsb.w * 0.7 * skip_back_scale, config.text_color, tostring(state.video_skip_back), ma)

    if L.btn_prev_ep then
        local prev_scale = draw_secondary_disc("btn_prev_ep", L.btn_prev_ep)
        draw_prev_episode_icon(ass, L.btn_prev_ep.cx, L.btn_prev_ep.cy,
            L.btn_prev_ep.w * 0.58 * prev_scale, config.text_color, "00", ma)
    end

    local bp = L.btn_play
    local play_interaction = hud_interaction("btn_play", bp)
    local play_scale = play_interaction == "pressed" and 0.96
        or (play_interaction == "hover" or play_interaction == "focused") and 1.04 or 1.0
    local play_radius = bp.w / 2 * play_scale
    -- A reload's freeze pauses mpv; show the pause state the host will restore.
    local play_paused = state.pause
    if state.transport_reloading and state.transport_reload_paused ~= nil then
        play_paused = state.transport_reload_paused
    end
    -- .hud-play-btn: a paper disc with an ink glyph and a soft shadow under it.
    -- (The redesigned HUD dropped the old paused "breathing" halo.)
    draw_circle(ass, bp.cx, bp.cy + math.floor(5 * sc), play_radius - math.floor(2 * sc), "000000", "C0", ma)
    draw_circle(ass, bp.cx, bp.cy, play_radius, config.text_color, "00", ma)
    if play_paused then
        draw_play_icon(ass, bp.cx, bp.cy, bp.w * (L.compact and 0.34 or 0.46), "110E0E", "00", ma)
    else
        draw_pause_icon(ass, bp.cx, bp.cy, bp.w * (L.compact and 0.34 or 0.46), "110E0E", "00", ma)
    end

    local bsf = L.btn_skip_fwd
    local skip_forward_scale = draw_secondary_disc("btn_skip_fwd", bsf)
    draw_skip_fwd_icon(ass, bsf.cx, bsf.cy,
        bsf.w * 0.7 * skip_forward_scale, config.text_color, tostring(state.video_skip_forward), ma)

    if L.btn_next_ep then
        local next_scale = draw_secondary_disc("btn_next_ep", L.btn_next_ep)
        draw_next_episode_icon(ass, L.btn_next_ep.cx, L.btn_next_ep.cy,
            L.btn_next_ep.w * 0.58 * next_scale, config.text_color, "00", ma)
    end

    -- 6. Utility rail (.hud-icon-btn): paper icons at full strength, a 10%
    -- white wash under the pointer or while the button's panel is open. A
    -- state is shown by the icon itself (muted speaker, captions on or off),
    -- never by a dot under the button.
    local rail_icon = math.floor(22 * sc)
    local function draw_utility_state(name, rect, expanded)
        draw_hud_surface(ass, name, rect, ma, false, expanded)
    end

    local bv = L.btn_volume
    if pill then
        draw_rounded_rect(ass, pill.x - 1, pill.y - 1, pill.x + pill.w + 1, pill.y + pill.h + 1,
            pill.h / 2 + 1, "FFFFFF", "E1", ma)
        draw_rounded_rect(ass, pill.x, pill.y, pill.x + pill.w, pill.y + pill.h,
            pill.h / 2, "131010", "12", ma)
    end
    local vb = L.volume_bar
    if bv then
        draw_utility_state("btn_volume", bv, pill ~= nil)
        draw_volume_icon(ass, bv.cx, bv.cy, math.floor(30 * sc),
            config.text_color, "00", ma, state.mute and 0 or state.volume, state.mute)
    end
    if bv and vb then
        local vol_ratio = state.dragging_volume
            and clamp(state.volume_drag_val / 100, 0, 1)
            or clamp(state.volume / 100, 0, 1)
        local volume_hover = state.dragging_volume or point_in_rect(mx, my, L.volume_slider)
        -- VolumeControl.tsx (hud): a 0.25rem track at 25% white, 0.375rem under the pointer.
        local volume_h = math.max(3, math.floor((volume_hover and 6 or config.volume_bar_height) * sc))
        draw_rounded_rect(ass, vb.x, vb.cy - volume_h / 2, vb.x + vb.w, vb.cy + volume_h / 2,
            volume_h / 2, "FFFFFF", "BF", ma)
        local vol_fill_x = vb.x + vb.w * vol_ratio
        if vol_fill_x > vb.x + 1 then
            draw_rounded_rect(ass, vb.x, vb.cy - volume_h / 2, vol_fill_x, vb.cy + volume_h / 2,
                volume_h / 2, config.text_color, "00", ma)
        end
        if volume_hover then
            draw_circle(ass, vol_fill_x, vb.cy, math.floor(config.volume_thumb_radius * sc),
                config.text_color, "00", ma)
        end
    end

    -- Hairline dividers between the volume, track and settings groups.
    for _, divider_x in ipairs(L.rail_dividers or {}) do
        local divider_half_h = math.floor(12 * sc)
        local divider_center_y = L.btn_play.cy
        draw_rect(ass, divider_x, divider_center_y - divider_half_h,
            divider_x + math.max(1, math.floor(sc)), divider_center_y + divider_half_h,
            config.text_color, "D9", ma)
    end

    -- A labelled rail button keeps its icon at the start and its value after it.
    -- .hud-rail-btn / .hud-icon-btn--labeled: 0.625rem, the icon, 0.375rem, the value.
    local function rail_icon_x(rect)
        return rect.label and (rect.x + math.floor(21 * sc)) or rect.cx
    end
    local function draw_rail_label(rect, alpha)
        if not rect.label or rect.label == "" then return end
        local text_x = rect.x + math.floor(38 * sc)
        local room = rect.x + rect.w - text_x - math.floor(8 * sc)
        draw_text(ass, text_x, rect.cy, ass_escape_text(truncate_display_text(rect.label, room, math.floor(13 * sc))),
            math.floor(13 * sc), config.text_color, alpha or "00", ma, 4, nil, true, bolder_weight.label)
    end

    local bcc = L.btn_cc
    local cc_active = state.active_subtitle >= 0
    draw_utility_state("btn_cc", bcc, native_menu_active("subtitle") or state.subtitle_menu_visible)
    draw_captions_icon(ass, rail_icon_x(bcc), bcc.cy, rail_icon,
        config.text_color, "00", ma, cc_active)
    draw_rail_label(bcc)

    local bchap = L.btn_chapters
    if bchap then
        draw_utility_state("btn_chapters", bchap, state.chapter_menu_visible or native_menu_active("chapters"))
        draw_chapters_icon(ass, rail_icon_x(bchap), bchap.cy, rail_icon,
            config.text_color, "00", ma)
        draw_rail_label(bchap)
    end

    local bcomp = L.btn_companion
    if bcomp then
        draw_utility_state("btn_companion", bcomp, state.companion ~= nil and state.companion.open == true)
        state.draw_sparkles_icon(ass, bcomp.cx, bcomp.cy, rail_icon, config.text_color, "00", ma)
    end

    local baudio = L.btn_audio
    if baudio then
        -- A single track leaves the button there but dim (aria-disabled: 42% paper).
        local audio_alpha = #state.audio_tracks > 1 and "00" or "94"
        draw_utility_state("btn_audio", baudio, state.audio_menu_visible or native_menu_active("audio"))
        draw_audio_lines_icon(ass, rail_icon_x(baudio), baudio.cy, rail_icon,
            config.text_color, audio_alpha, ma)
        draw_rail_label(baudio, audio_alpha)
    end


    local bq = L.btn_quality
    if bq then
    local quality_active = state.quality_menu_visible or native_menu_active("quality") or native_menu_active("speed")
    draw_hud_surface(ass, "btn_quality", bq, ma, false, quality_active)
    local gear_x = (bq.label or bq.badge) and (bq.x + math.floor(21 * sc)) or bq.cx
    draw_settings_icon(ass, gear_x, bq.cy, rail_icon, config.text_color, "00", ma)
    local badge_x = bq.x + math.floor(38 * sc)
    if bq.label then
        draw_text(ass, bq.x + math.floor(38 * sc), bq.cy, ass_escape_text(bq.label), math.floor(13 * sc),
            config.text_color, "00", ma, 4, nil, true, bolder_weight.label)
        badge_x = bq.x + bq.w - math.floor(14 * sc) - (bq.badge_w or 0)
    end
    if bq.badge then
        -- .hud-speed-badge: the changed speed on an accent pill.
        local badge_h = math.floor(18 * sc)
        draw_rounded_rect(ass, badge_x, bq.cy - badge_h / 2, badge_x + bq.badge_w, bq.cy + badge_h / 2,
            badge_h / 2, config.accent_color, "00", ma)
        draw_text(ass, badge_x + bq.badge_w / 2, bq.cy, ass_escape_text(bq.badge), math.floor(11 * sc),
            config.accent_foreground or "171414", "00", ma, 5, nil, true, bolder_weight.badge)
    end

    end
    local bst = L.btn_stats
    if bst then
    local stats_active = state.stats_visible
    draw_utility_state("btn_stats", bst, stats_active)
    draw_info_icon(ass, bst.cx, bst.cy, math.floor(20 * sc),
        config.text_color, stats_active and "00" or "38", ma)

    end
    local bpip = L.btn_pip
    if bpip then
    draw_utility_state("btn_pip", bpip, state.picture_in_picture)
    draw_pip_icon(ass, bpip.cx, bpip.cy, bpip.w * 0.66,
        config.text_color, "20", ma)

    end
    local fill = L.btn_fill
    if fill then
        draw_utility_state("btn_fill", fill, mp.get_property_number("panscan", 0) > 0)
        draw_text(ass, fill.cx, fill.cy, ass_escape_text(truncate_display_text(T("settingsManifest.player.video_gravity.option.fit"), fill.w, math.floor(11 * sc))),
            math.floor(11 * sc), config.text_color, "20", ma, 5, nil, false, bolder_weight.label)
    end
    local more = L.btn_more
    if more then
        draw_utility_state("btn_more", more, state.compact_menu_visible or native_menu_active("more"))
        -- Lucide MoreHorizontal: three dots on the centre line.
        local dot_r = math.max(2, math.floor(1.8 * sc + 0.5))
        for offset = -1, 1 do
            local dot_x = more.cx + offset * math.floor(7 * sc)
            draw_rounded_rect(ass, dot_x - dot_r, more.cy - dot_r, dot_x + dot_r, more.cy + dot_r,
                dot_r, config.text_color, "00", ma)
        end
    end
    local bf = L.btn_fullscreen
    draw_utility_state("btn_fullscreen", bf, false)
    draw_fullscreen_icon(ass, bf.cx, bf.cy, math.floor(30 * sc),
        config.text_color, "00", ma, state.fullscreen)

    -- Native keyboard/controller focus. ASS controls are not real DOM
    -- elements, so provide the same visible focus affordance the WebUI gets
    -- from browser focus rings.
    if state.controller_focus_name
        and not state.native_menu_request
        and not state.subtitle_menu_visible
        and not state.quality_menu_visible
        and not state.audio_menu_visible
        and not state.chapter_menu_visible then
        local focus_rect = L[state.controller_focus_name]
        if focus_rect and hud_interaction(state.controller_focus_name, focus_rect) ~= "disabled" then
            local inset = math.max(1, math.floor(2 * sc))
            local thickness = math.max(1, math.floor(2 * sc))
            local x1 = focus_rect.x - inset
            local y1 = focus_rect.y - inset
            local x2 = focus_rect.x + focus_rect.w + inset
            local y2 = focus_rect.y + focus_rect.h + inset
            draw_rect(ass, x1, y1, x2, y1 + thickness, config.accent_color, "10", ma)
            draw_rect(ass, x1, y2 - thickness, x2, y2, config.accent_color, "10", ma)
            draw_rect(ass, x1, y1, x1 + thickness, y2, config.accent_color, "10", ma)
            draw_rect(ass, x2 - thickness, y1, x2, y2, config.accent_color, "10", ma)
        end
    end

    -- Watch Party panel mirrors WatchTogetherPanel.tsx: top-right glass card,
    -- live connection status, room code/viewer count, policy, and host actions.
    state.watch_party_actions = {}
    local party = state.watch_party
    if party and party.visible then
        local native_party = state.native_party_scope and L.btn_party
        -- The open companion panel holds the card's corner, so the card steps back until it closes.
        if not (state.companion and state.companion.open) then
            local panel_w = native_party and L.btn_party.w or math.floor(224 * sc)
            local panel_h = native_party and L.btn_party.h or math.floor(((party.is_host and 132 or 88) + (state.room_quality_offer and 38 or 0)) * sc)
            local panel_x = W - math.floor(16 * sc) - panel_w
            local panel_y = math.floor(16 * sc)
            draw_rounded_rect(ass, panel_x - 1, panel_y - 1,
                panel_x + panel_w + 1, panel_y + panel_h + 1,
                math.floor(12 * sc), config.text_color, "E8", ma)
            draw_rounded_rect(ass, panel_x, panel_y,
                panel_x + panel_w, panel_y + panel_h,
                math.floor(12 * sc), "000000", "33", ma)

            local connection = tostring(party.connection_state or "disconnected")
            local connection_label = connection == "connected" and T("web.watchTogether.connection.connected")
                or connection == "connecting" and T("web.watchTogether.connection.connecting")
                or connection == "reconnecting" and T("web.player.connection.reconnecting")
                or T("watchParty.connection.disconnected")
            local dot_color = connection == "connected" and "55C878"
                or (connection == "connecting" or connection == "reconnecting") and "3FC5F0"
                or "8A8A8A"
            draw_text(ass, panel_x + math.floor(12 * sc), panel_y + math.floor(17 * sc),
                ass_escape_text(truncate_display_text(i18n.upper("web.player.watchTogether.title"), math.floor(86 * sc), math.floor(10 * sc))),
                math.floor(10 * sc), config.text_color, "66", ma, 4, nil, true, bolder_weight.badge)
            draw_circle(ass, panel_x + math.floor(105 * sc), panel_y + math.floor(17 * sc),
                math.max(2, math.floor(3 * sc)), dot_color, "00", ma)
            draw_text(ass, panel_x + math.floor(113 * sc), panel_y + math.floor(17 * sc),
                ass_escape_text(truncate_display_text(connection_label, panel_w - math.floor(125 * sc), math.floor(10 * sc))),
                math.floor(10 * sc), config.text_color, "66", ma, 4, nil, false, bolder_weight.secondary)

            draw_text(ass, panel_x + math.floor(12 * sc), panel_y + math.floor(43 * sc),
                ass_escape_text(party.code or T("web.player.watchTogether.codePending")), math.floor(18 * sc),
                config.text_color, "00", ma, 4, "Consolas", true, bolder_weight.label)
            local viewers = tonumber(party.member_count) or 0
            draw_text(ass, panel_x + math.floor(92 * sc), panel_y + math.floor(43 * sc),
                ass_escape_text(truncate_display_text(TN("web.player.watchTogether.viewerCount", viewers), panel_w - math.floor(100 * sc), math.floor(11 * sc))),
                math.floor(11 * sc), config.text_color, "80", ma, 4, nil, false, bolder_weight.secondary)

            local policy_label = party.guests_can_seek and "Shared playback controls" or T(party.is_host
                and (party.guest_control_policy == "guest_play_pause"
                    and "web.player.watchTogether.policy.guestsCanPause" or "web.player.watchTogether.policy.hostOnly")
                or (party.can_control_transport
                    and "web.player.watchTogether.policy.youCanPause" or "web.player.watchTogether.policy.hostControls"))
            if native_party then
                local rect = L.btn_party
                table.insert(state.watch_party_actions, {x=rect.x,y=rect.y,w=rect.w,h=rect.h,action='native-party'})
                if state.controller_focus_name == 'btn_party' or point_in_rect(state.mouse_x, state.mouse_y, rect) then
                    draw_rounded_rect(ass, panel_x, panel_y, panel_x+panel_w, panel_y+panel_h,
                        math.floor(12*sc), config.text_color, 'DF', ma)
                end
            end
            draw_text(ass, panel_x + math.floor(12 * sc), panel_y + math.floor(64 * sc),
                ass_escape_text(truncate_display_text(policy_label, panel_w - math.floor(24 * sc), math.floor(11 * sc))),
                math.floor(11 * sc), config.text_color, "80", ma, 4, nil, false, bolder_weight.secondary)

            if party.is_host and not native_party then
                draw_rect(ass, panel_x + math.floor(12 * sc), panel_y + math.floor(82 * sc),
                    panel_x + panel_w - math.floor(12 * sc), panel_y + math.floor(83 * sc),
                    config.text_color, "EB", ma)
                local function party_button(action, label, x, width, danger)
                    local y = panel_y + math.floor(94 * sc)
                    local h = math.floor(25 * sc)
                    draw_rounded_rect(ass, x, y, x + width, y + h, math.floor(6 * sc),
                        danger and "3434EF" or config.text_color,
                        danger and "B8" or "DE", ma)
                    draw_text(ass, x + width / 2, y + h / 2,
                        ass_escape_text(truncate_display_text(label, width - math.floor(6 * sc), math.floor(11 * sc))),
                        math.floor(11 * sc), danger and "D8D8FF" or config.text_color,
                        danger and "10" or "28", ma, 5, nil, true, bolder_weight.label)
                    table.insert(state.watch_party_actions,
                        { x = x, y = y, w = width, h = h, action = action })
                end
                local invite_x = panel_x + math.floor(12 * sc)
                party_button("invite", T("web.player.watchTogether.invite"), invite_x, math.floor(50 * sc), false)
                party_button("toggle-policy",
                    T(party.guest_control_policy == "guest_play_pause" and "web.player.watchTogether.setHostOnly"
                        or "web.player.watchTogether.allowPause"),
                    invite_x + math.floor(56 * sc), math.floor(82 * sc), false)
                party_button("end", T("web.player.watchTogether.end"), panel_x + panel_w - math.floor(52 * sc),
                    math.floor(40 * sc), true)
            end

            if state.room_quality_offer and not native_party then
                local y = panel_y + panel_h - math.floor(34 * sc)
                local x = panel_x + math.floor(12 * sc)
                local width = panel_w - math.floor(24 * sc)
                draw_rounded_rect(ass, x, y, x + width, y + math.floor(26 * sc), math.floor(6 * sc), config.text_color, "DE", ma)
                draw_text(ass, x + width / 2, y + math.floor(13 * sc), ass_escape_text(truncate_display_text(T("web.player.room.lowerQuality"), width, math.floor(11 * sc))),
                    math.floor(11 * sc), config.text_color, "00", ma, 5, nil, true, bolder_weight.label)
                table.insert(state.watch_party_actions, { x = x, y = y, w = width, h = math.floor(26 * sc), action = "lower-quality" })
            end
        end

        if party.playback_state == "waiting" or party.catching_up then
            local sync_w = math.floor(180 * sc)
            local sync_h = math.floor(68 * sc)
            local sync_x = W / 2 - sync_w / 2
            local sync_y = H / 2 - sync_h / 2
            draw_rounded_rect(ass, sync_x - 1, sync_y - 1,
                sync_x + sync_w + 1, sync_y + sync_h + 1,
                math.floor(8 * sc), config.text_color, "D9", ma)
            draw_rounded_rect(ass, sync_x, sync_y,
                sync_x + sync_w, sync_y + sync_h,
                math.floor(8 * sc), "000000", "4C", ma)
            draw_text(ass, W / 2, H / 2 - math.floor(9 * sc), ass_escape_text(i18n.upper("web.player.watchTogether.member.syncing")),
                math.floor(10 * sc), config.text_color, "68", ma, 5, nil, true)
            draw_text(ass, W / 2, H / 2 + math.floor(13 * sc), ass_escape_text(truncate_display_text(
                T(party.catching_up and "web.player.room.catchingUp" or "web.player.room.syncing"), sync_w - math.floor(12 * sc), math.floor(14 * sc))),
                math.floor(14 * sc), config.text_color, "00", ma, 5, nil, true)
        end

        if party.is_host and state.watch_party_end_confirm and not native_party then
            local confirm_w = math.floor(330 * sc)
            local confirm_h = math.floor(142 * sc)
            local confirm_x = W / 2 - confirm_w / 2
            local confirm_y = H / 2 - confirm_h / 2
            draw_rounded_rect(ass, confirm_x - 1, confirm_y - 1,
                confirm_x + confirm_w + 1, confirm_y + confirm_h + 1,
                math.floor(10 * sc), config.text_color, "D8", ma)
            draw_rounded_rect(ass, confirm_x, confirm_y,
                confirm_x + confirm_w, confirm_y + confirm_h,
                math.floor(10 * sc), "101010", "0C", ma)
            draw_text(ass, confirm_x + math.floor(18 * sc), confirm_y + math.floor(28 * sc),
                ass_escape_text(truncate_display_text(T("web.watchTogether.endDialog.title"), confirm_w - math.floor(36 * sc), math.floor(17 * sc))),
                math.floor(17 * sc), config.text_color, "00", ma, 4, nil, true)
            draw_text(ass, confirm_x + math.floor(18 * sc), confirm_y + math.floor(57 * sc),
                ass_escape_text(truncate_display_text(T("web.watchTogether.endDialog.description"), confirm_w - math.floor(36 * sc), math.floor(12 * sc))),
                math.floor(12 * sc),
                config.text_color, "72", ma, 4, nil, false)
            local button_y = confirm_y + math.floor(92 * sc)
            local button_h = math.floor(32 * sc)
            local cancel_x = confirm_x + confirm_w - math.floor(174 * sc)
            local end_x = confirm_x + confirm_w - math.floor(92 * sc)
            draw_rounded_rect(ass, cancel_x, button_y, cancel_x + math.floor(72 * sc), button_y + button_h,
                math.floor(6 * sc), config.text_color, "DE", ma)
            draw_text(ass, cancel_x + math.floor(36 * sc), button_y + button_h / 2,
                ass_escape_text(truncate_display_text(T("common.cancel"), math.floor(68 * sc), math.floor(12 * sc))),
                math.floor(12 * sc), config.text_color, "28", ma, 5, nil, true)
            draw_rounded_rect(ass, end_x, button_y, end_x + math.floor(74 * sc), button_y + button_h,
                math.floor(6 * sc), "3434EF", "86", ma)
            draw_text(ass, end_x + math.floor(37 * sc), button_y + button_h / 2,
                ass_escape_text(truncate_display_text(T("watchParty.end.confirm"), math.floor(70 * sc), math.floor(12 * sc))),
                math.floor(12 * sc), "D8D8FF", "08", ma, 5, nil, true)
            table.insert(state.watch_party_actions,
                { x = cancel_x, y = button_y, w = math.floor(72 * sc), h = button_h, action = "cancel-end" })
            table.insert(state.watch_party_actions,
                { x = end_x, y = button_y, w = math.floor(74 * sc), h = button_h, action = "confirm-end" })
        end
    end

    state.compact_menu_items = {}
    if state.compact_menu_visible and L.btn_more then
        local entries = {}
        -- Full rails keep audio and chapters on the rail, and the mute button
        -- with or without its slider. Compact rails keep everything here.
        if L.compact and #state.audio_tracks > 1 then table.insert(entries, {name="btn_audio", label=T("web.player.audioMenu.trigger")}) end
        if L.compact and #state.chapters > 0 then table.insert(entries, {name="btn_chapters", label=T("web.player.chaptersMenu.trigger")}) end
        for _, entry in ipairs({
            {name="btn_stats", label=T("web.player.controls.playbackInfo")}, {name="btn_pip", label=T("web.player.controls.pictureInPictureItem")},
            -- "Contain video" is native-only (the web has no fill toggle-back label).
            {name="btn_fill", label=mp.get_property_number("panscan", 0) > 0 and "Contain video" or T("web.player.controls.fillScreen")}}) do
            table.insert(entries, entry)
        end
        if not L.volume_inline and not L.volume_pop then
            table.insert(entries, {name="btn_volume_down", label="Volume -"})
            table.insert(entries, {name="btn_volume_up", label="Volume +"})
            if L.compact then table.insert(entries, {name="btn_volume", label="Mute / unmute"}) end
        end
        -- PlayerControlsParts.tsx MoreMenuItems: "Report an issue" is last, only while the host offers it.
        if state.report_available then table.insert(entries, {name="btn_report", label=T("web.issues.actions.reportProblem")}) end
        local row_h = math.floor(40 * sc)
        local width = math.min(W - 24 * sc, math.floor(280 * sc))
        -- Compact touch surfaces use a generous sheet above the transport row.
        local x = W - width - 12 * sc
        local y = math.max(12 * sc, L.bar.y - row_h * #entries - 8 * sc)
        draw_rounded_rect(ass, x, y, x + width, y + row_h * #entries, 12 * sc, "171717", "10", ma)
        for index, entry in ipairs(entries) do
            local enabled = hud_control_enabled(entry.name)
            local rect = {x=x, y=y+(index-1)*row_h, w=width, h=row_h, name=entry.name, disabled=not enabled}
            L["overflow_" .. entry.name] = rect
            table.insert(state.compact_menu_items, rect)
            if enabled and (state.controller_focus_name == "overflow_" .. entry.name or point_in_rect(state.mouse_x, state.mouse_y, rect)) then
                draw_rect(ass, x, rect.y, x+width, rect.y+row_h, config.text_color, "DC", ma)
            end
            draw_text(ass, x+16*sc, rect.y+row_h/2, ass_escape_text(truncate_display_text(entry.label, width - 32 * sc, math.floor(13*sc))),
                math.floor(13*sc), config.text_color, enabled and "00" or "A0", ma, 4, nil, false, bolder_weight.label)
        end
    end

    -- Update overlay
    if not state.osc_overlay then
        state.osc_overlay = mp.create_osd_overlay("ass-events")
        state.osc_overlay_shown = false
    end
    if L.touch and state.native_menu_request then
        draw_rect(ass, 0, 0, W, H, "000000", "73", ma)
    end
    set_osc_overlay(ass.text, W, H)
end

--------------------------------------------------------------------------------
-- Stats Overlay
--------------------------------------------------------------------------------

-- Format bytes to human-readable size
local function format_file_size(bytes)
    if not bytes or bytes <= 0 then return TF("web.common.format.size.bytes", { size = "0" }) end
    if bytes >= 1073741824 then return TF("web.common.format.size.gib", { size = i18n.decimal(bytes / 1073741824, 1) }) end
    if bytes >= 1048576 then return TF("web.common.format.size.mib", { size = i18n.decimal(bytes / 1048576, 1) }) end
    if bytes >= 1024 then return TF("web.common.format.size.kib", { size = i18n.decimal(bytes / 1024, 1) }) end
    return TF("web.common.format.size.bytes", { size = string.format("%d", bytes) })
end

-- The Silo API reports source bitrates in kbps. Keep the two WebUI
-- presentation styles distinct: aggregate/video bitrates are Mbps with one
-- decimal, while the selected audio-track bitrate stays in whole kbps.
local function format_mbps_from_kbps(kbps)
    if not kbps or kbps <= 0 then return "" end
    return TF("web.common.format.bitrate.mbps", { rate = i18n.decimal(kbps / 1000, 1) })
end

local function format_kbps(kbps)
    if not kbps or kbps <= 0 then return "" end
    return TF("web.common.format.bitrate.kbps", { rate = i18n.decimal(kbps, 0) })
end

local function format_sample_rate(hz)
    if not hz or hz <= 0 then return "" end
    return TF("web.common.format.sampleRate", { rate = i18n.grouped(hz) })
end

local function format_color_range(value)
    local normalized = string.lower(tostring(value or ""))
    if normalized == "tv" then return T("web.player.info.colorRangeLimited") end
    if normalized == "pc" then return T("web.player.info.colorRangeFull") end
    if normalized == "unknown" then return T("web.player.info.colorRangeUnknown") end
    return ""
end

-- Fixed-pitch diagnostics use a width budget, preserving every UTF-8 character.
-- Long rows stack label above value instead of letting two columns collide.
local function stats_text_lines(value, capacity)
    local chars = {}
    for char in tostring(value or ""):gmatch("[%z\1-\127\194-\244][\128-\191]*") do
        table.insert(chars, char)
    end
    local lines, start, index, used, space = {}, 1, 1, 0, nil
    while index <= #chars do
        local char = chars[index]
        local units = #char > 1 and 2 or 1
        if used + units > capacity and index > start then
            local last = space or (index - 1)
            table.insert(lines, table.concat(chars, "", start, last))
            start, index, used, space = last + 1, last + 1, 0, nil
        else
            used = used + units
            if char == " " then space = index end
            index = index + 1
        end
    end
    if start <= #chars then table.insert(lines, table.concat(chars, "", start)) end
    if #lines == 0 then table.insert(lines, "") end
    return lines
end

local function render_stats()
    if not state.stats_visible or (state.live_tv.program and state.live_tv.browsing) then
        state.stats_panel_rect = nil
        state.stats_scroll_max = 0
        if state.stats_overlay then
            state.stats_overlay.data = ""
            state.stats_overlay:update()
        end
        -- A scheduled program's panel is hidden, not closed, while the channel list owns focus.
        if state.stats_visible then return end
        -- Tell the host once that the panel it was given rows for has closed,
        -- so its More menu can report whether Playback Info is shown.
        if state.stats_rows_sent then
            mp.commandv("script-message", "silo-stats-panel-rows", "close", "")
        end
        state.stats_rows_sent = nil
        -- A channel's panel is fed by the host while it is open.
        if state.live_tv.info_told then state.live_tv.tell_info(false) end
        return
    end

    -- A channel has rows of its own, which the host builds.
    if state.live_tv.on then return state.live_tv.render_info() end

    update_osd_dimensions()
    local W = state.osd_width
    local H = state.osd_height

    local fallback = "\xe2\x80\x94"
    local function shown(value)
        if value == nil or tostring(value) == "" then return fallback end
        return tostring(value)
    end

    -- Build all sections
    local sections = {}

    -- Section 1: Player
    -- Section headers and catalog labels follow the interface language. The
    -- desktop-only diagnostics below (display area, scaling, upscaler,
    -- measured rates and their status words) have no catalog equivalent and
    -- remain English.
    local s1 = { header = i18n.upper("web.player.info.section.player"), rows = {}, locale_generation = osc_locale.generation }
    table.insert(s1.rows, { id = "player.player", label = T("web.player.info.player"), value = "libmpv (GPU)" })
    table.insert(s1.rows, { id = "player.playMethod", label = T("web.player.info.playMethod"), value = shown(state.play_method_str) })
    table.insert(s1.rows, { id = "player.protocol", label = T("web.player.info.protocol"), value = shown(state.protocol_str) })
    table.insert(s1.rows, { id = "player.streamType", label = T("web.player.info.streamType"), value = shown(state.stream_type_str) })
    -- Desktop-only (no catalog key): the direct-connections path, only when the host sends one.
    if state.connection_path_str ~= "" then
        table.insert(s1.rows, { id = "player.connectionPath", label = "Connection", value = state.connection_path_str })
    end
    if state.media_info and state.media_info.requested_source and state.media_info.requested_source ~= "" then
        table.insert(s1.rows, { id = "player.autoSwitchedFrom", label = T("web.player.info.autoSwitchedFrom"), value = state.media_info.requested_source })
    end
    if state.media_info and state.media_info.buffering_limit and state.media_info.buffering_limit ~= "" then
        table.insert(s1.rows, { id = "player.auto-quality-limit", label = "Auto quality limit", value = state.media_info.buffering_limit })
    end
    table.insert(sections, s1)

    -- Section 2: Video Info (live)
    local s2 = { header = i18n.upper("web.player.info.section.video"), rows = {} }
    table.insert(s2.rows, { id = "video.display-area", label = "Display area", value = string.format("%dx%d", W, H) })
    local vw = mp.get_property_number("video-params/w")
    local vh = mp.get_property_number("video-params/h")
    -- These are real frames after video filters, before the renderer fits
    -- them to the window. Never infer processing resolution from the monitor.
    local ow = mp.get_property_number("video-out-params/w")
    local oh = mp.get_property_number("video-out-params/h")
    local source_known = vw and vh and vw > 0 and vh > 0
    local output_known = ow and oh and ow > 0 and oh > 0
    local processed = output_known and string.format("%dx%d", ow, oh) or fallback
    if output_known and (ow == 3840 or ow == 4096) and oh == 2160 then
        processed = processed .. " (4K)"
    end
    table.insert(s2.rows, { id = "video.source", label = "Source video", value =
        source_known and string.format("%dx%d", vw, vh) or fallback })
    table.insert(s2.rows, { id = "video.processed", label = "Processed video", value = processed })
    local factor = fallback
    local pixel_factor = fallback
    local enlarged = source_known and output_known and ow > vw and oh > vh
    if source_known and output_known then
        pixel_factor = string.format("%.2fx", (ow * oh) / (vw * vh))
        if enlarged then
            local sx, sy = ow / vw, oh / vh
            factor = math.abs(sx - sy) < 0.01 and string.format("%.2fx", sx)
                or string.format("%.2fx / %.2fx", sx, sy)
        else
            factor = "None"
        end
    end
    local driver_upscaler = nil
    for _, filter in ipairs(mp.get_property_native("vf", {}) or {}) do
        if filter.name == "d3d11vpp" and filter.enabled ~= false and
            filter.params then
            local mode = filter.params["scaling-mode"]
            if mode == "nvidia" then driver_upscaler = "RTX VSR (requested)" end
            if mode == "intel" then driver_upscaler = "Intel VSR (requested)" end
        end
    end
    local neural_requested = false
    for _, shader in ipairs(mp.get_property_native("glsl-shaders", {}) or {}) do
        if tostring(shader):match("FSRCNNX_x2_8%-0%-4%-1%.glsl$") then
            neural_requested = true
        end
    end
    table.insert(s2.rows, { id = "video.scale", label = "Scale per dimension", value = factor })
    table.insert(s2.rows, { id = "video.pixel-count", label = "Pixel count", value = pixel_factor })
    table.insert(s2.rows, { id = "video.upscaler", label = "Upscaler", value = driver_upscaler or (neural_requested and "FSRCNNX AI (requested)")
        or (enlarged and "Other video filter" or "Normal renderer") })
    if neural_requested and source_known then
        -- GLSL hooks run after video-out-params. Their requested reconstruction
        -- must not be presented as a measured video-filter output resolution.
        table.insert(s2.rows, { id = "video.ai-luma-reconstruction", label = "AI luma reconstruction (requested)",
            value = string.format("%dx%d (2x)", vw * 2, vh * 2) })
    end
    local enhancement_status = mp.get_property_native("user-data/silo-upscaling-status", "")
    if enhancement_status ~= "" then
        table.insert(s2.rows, { id = "video.enhancement-status", label = "Enhancement status", value = enhancement_status })
    end
    local dropped = (mp.get_property_number("frame-drop-count") or 0)
                  + (mp.get_property_number("decoder-frame-drop-count") or 0)
    table.insert(s2.rows, { id = "video.droppedFrames", label = T("web.player.info.droppedFrames"), value = tostring(dropped) })
    table.insert(s2.rows, { id = "video.corruptedFrames", label = T("web.player.info.corruptedFrames"), value = "0" })
    table.insert(sections, s2)

    -- Section 3: Playback Stream Info
    local s3 = { header = i18n.upper("web.player.info.section.stream"), rows = {} }
    table.insert(s3.rows, { id = "stream.videoCodec", label = T("web.player.info.videoCodec"), value = shown(state.stream_codec_video) })
    table.insert(s3.rows, { id = "stream.audioCodec", label = T("web.player.info.audioCodec"), value = shown(state.stream_codec_audio) })
    local target = state.stream_target_video_kbps or 0
    table.insert(s3.rows, { id = "stream.target-video-bitrate", label = "Target video bitrate", value = target > 0 and
        format_mbps_from_kbps(target) or ((state.play_method_id or (state.play_method_str == "Transcode" and "transcode")) == "transcode" and "Unavailable" or "Not applicable") })
    -- mpv measures compressed packets in bits/second, before video processing.
    -- These are media rates, not download speed (which includes buffering).
    local video_bps = mp.get_property_number("video-bitrate") or 0
    local audio_bps = mp.get_property_number("audio-bitrate") or 0
    table.insert(s3.rows, { id = "stream.video-bitrate-measured", label = "Video bitrate (measured)", value = video_bps > 0 and
        format_mbps_from_kbps(video_bps / 1000) or "Unavailable" })
    table.insert(s3.rows, { id = "stream.audio-bitrate-measured", label = "Audio bitrate (measured)", value = audio_bps > 0 and
        format_kbps(audio_bps / 1000) or "Unavailable" })
    table.insert(sections, s3)

    -- Section 4: current source file, matching playback-info.ts.
    local s4 = { header = i18n.upper("web.player.info.section.source"), rows = {} }
    local mi = state.media_info
    if mi then
        table.insert(s4.rows, { id = "source.container", label = T("web.player.info.container"), value = shown(mi.container) })
        table.insert(s4.rows, { id = "source.size", label = T("web.player.info.size"), value = mi.file_size and mi.file_size > 0 and
            format_file_size(mi.file_size) or fallback })
        table.insert(s4.rows, { id = "source.bitrate", label = T("web.player.info.bitrate"), value = mi.bitrate and mi.bitrate > 0 and
            format_mbps_from_kbps(mi.bitrate) or fallback })
        local video_codec = mi.codec_video and string.upper(mi.codec_video) or ""
        if video_codec ~= "" and mi.video_profile and mi.video_profile ~= "" then
            video_codec = video_codec .. " " .. mi.video_profile
        end
        table.insert(s4.rows, { id = "source.videoCodec", label = T("web.player.info.videoCodec"), value = shown(video_codec) })
        table.insert(s4.rows, { id = "source.videoBitrate", label = T("web.player.info.videoBitrate"), value = mi.video_bitrate and mi.video_bitrate > 0 and
            format_mbps_from_kbps(mi.video_bitrate) or "Not supplied" })
        table.insert(s4.rows, { id = "source.videoRangeType", label = T("web.player.info.videoRangeType"), value = shown(mi.video_range) })
        table.insert(s4.rows, { id = "source.colorRange", label = T("web.player.info.colorRange"), value = shown(format_color_range(mi.color_range)) })
        local audio_codec = mi.audio_title and mi.audio_title ~= "" and mi.audio_title or
            (mi.codec_audio and string.upper(mi.codec_audio) or "")
        table.insert(s4.rows, { id = "source.audioCodec", label = T("web.player.info.audioCodec"), value = shown(audio_codec) })
        table.insert(s4.rows, { id = "source.audioBitrate", label = T("web.player.info.audioBitrate"), value = mi.audio_bitrate and mi.audio_bitrate > 0 and
            format_kbps(mi.audio_bitrate) or "Not supplied" })
        table.insert(s4.rows, { id = "source.audioChannels", label = T("web.player.info.audioChannels"), value = mi.audio_channels and mi.audio_channels > 0 and
            tostring(mi.audio_channels) or fallback })
        local sample_rate = fallback
        if mi.audio_sample_rate and mi.audio_sample_rate > 0 then
            sample_rate = format_sample_rate(mi.audio_sample_rate)
        end
        table.insert(s4.rows, { id = "source.audioSampleRate", label = T("web.player.info.audioSampleRate"), value = sample_rate })
    else
        for _, key in ipairs({ "container", "size", "bitrate", "videoCodec", "videoBitrate",
            "videoRangeType", "colorRange", "audioCodec", "audioBitrate",
            "audioChannels", "audioSampleRate" }) do
            table.insert(s4.rows, { id = "source." .. key, label = T("web.player.info." .. key), value = fallback })
        end
    end
    table.insert(sections, s4)

    state.draw_stats_panel(sections)
end

-- The panel's frame and rows: the library player's sections in the top-left corner, or, with a place, a live
-- channel's, whose values are sentences as often as figures and wrap at the right as the WebUI's do.
function state.draw_stats_panel(sections, place)
    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height

    local sc = ui_scale()
    local fs = math.floor(14 * sc)
    local fs_small = math.max(math.floor(12 * sc), 10)
    local padding = math.floor(16 * sc)
    local line_h = math.floor(20 * sc)
    local section_gap = 12
    local header_h = line_h + 4
    local box_x = place and place.x or math.floor(16 * sc)
    local box_y = place and place.y or math.floor(48 * sc)

    -- The ASS panel has no UI Automation peers. Hand the host its displayed
    -- sections when the panel opens and again whenever a displayed value
    -- changes, so the spoken text follows the live panel instead of freezing
    -- at its first paint. The host decides which changes are worth speaking.
    -- Stable row ids are independent of the translated headers and labels.
    -- Only these explicit fields cross; no URL/header/property dump.
    local rows_json = require("mp.utils").format_json(sections)
    if rows_json and rows_json ~= state.stats_rows_sent then
        local reason = state.stats_rows_sent and "update" or "open"
        state.stats_rows_sent = rows_json
        mp.commandv("script-message", "silo-stats-panel-rows", reason, rows_json)
    end

    -- Wrap rows to a column's width and return each section's height,
    -- including its gap and header.
    local glyph_width = fs * 0.62 -- Consolas fixed-pitch cell, with a small safety margin
    local function measure_sections(content_width)
        local capacity = math.max(1, math.floor(content_width / glyph_width))
        local label_gap = math.ceil(16 * sc / glyph_width)
        local heights = {}
        for index, sec in ipairs(sections) do
            local height = section_gap + header_h
            for _, row in ipairs(sec.rows) do
                if place then
                    local label_w = row.label ~= "" and state.live_tv.measure(row.label, fs) + math.floor(16 * sc) or 0
                    -- A value of one word that does not fit beside its label, an id, takes the next line unbroken.
                    row.below = label_w > content_width * 0.6 or (label_w > 0 and not row.value:find("%s")
                        and state.live_tv.measure(row.value, fs) > content_width - label_w)
                    row.value_lines = state.live_tv.wrap(row.value, content_width - (row.below and 0 or label_w), fs)
                    row.height = line_h * (row.below and (1 + #row.value_lines) or math.max(1, #row.value_lines))
                else
                    row.label_lines = stats_text_lines(row.label, capacity)
                    row.value_lines = stats_text_lines(row.value, capacity)
                    row.stacked = #row.label + #row.value + label_gap > capacity
                    row.height = line_h * (row.stacked and (#row.label_lines + #row.value_lines) or 1)
                end
                height = height + row.height
            end
            heights[index] = height
        end
        return heights
    end
    local function height_of(heights, first, last)
        local total = 0
        for index = first, last do total = total + heights[index] end
        return total
    end

    -- Match the WebUI's max-h-[calc(100%-6rem)] behavior. ASS overlays do not
    -- provide a native scroll view, so render a bounded viewport and let the
    -- mouse wheel move its content instead of drawing beyond a short window.
    local max_box_h = place and place.max_h or math.max(math.floor(180 * sc), H - math.floor(96 * sc))
    -- Top padding, header row ("Playback Info" + close X), bottom padding.
    local chrome_h = padding + line_h + 8 + padding

    -- The original single 380px column stays in the top-left corner. When it
    -- would need scrolling, the same panel grows a second column to the right
    -- so common window sizes show every row at once. Scrolling remains only
    -- for windows too small for both columns.
    local column_w = math.max(1, (place and place.w or math.min(math.floor(380 * sc), W - box_x * 2)) - padding * 2)
    local column_gap = math.floor(24 * sc)
    local heights = measure_sections(column_w)
    local columns = { { first = 1, last = #sections } }
    local two_column_w = math.floor(348 * sc)
    if not place and chrome_h + height_of(heights, 1, #sections) > max_box_h and #sections > 1 and
        padding * 2 + two_column_w * 2 + column_gap <= W - box_x * 2 then
        column_w = two_column_w
        heights = measure_sections(column_w)
        local best_split, best_h
        for split = 1, #sections - 1 do
            local tallest = math.max(height_of(heights, 1, split), height_of(heights, split + 1, #sections))
            if not best_h or tallest < best_h then best_split, best_h = split, tallest end
        end
        columns = { { first = 1, last = best_split }, { first = best_split + 1, last = #sections } }
    end
    local box_w = padding * 2 + column_w * #columns + column_gap * (#columns - 1)
    local total_h = chrome_h
    for index, column in ipairs(columns) do
        column.left = box_x + padding + (index - 1) * (column_w + column_gap)
        column.right = column.left + column_w
        total_h = math.max(total_h, chrome_h + height_of(heights, column.first, column.last))
    end

    local box_h = math.min(total_h, max_box_h)
    state.stats_scroll_max = math.max(0, total_h - box_h)
    state.stats_scroll_offset = clamp(state.stats_scroll_offset or 0, 0, state.stats_scroll_max)
    state.stats_panel_rect = { x = box_x, y = box_y, w = box_w, h = box_h }

    -- .hud-panel: near-black glass (rgb(16 16 19 / 0.93)), a hairline edge, 1rem corners.
    local panel_r = math.floor(16 * sc)
    draw_rounded_rect(ass, box_x - 1, box_y - 1, box_x + box_w + 1, box_y + box_h + 1,
        panel_r + 1, "FFFFFF", "E1", 1.0)
    draw_rounded_rect(ass,
        box_x, box_y,
        box_x + box_w, box_y + box_h,
        panel_r,
        "131010", "12", 1.0)

    local cy = box_y + padding

    -- Header: "Playback Info"
    draw_text(ass, box_x + padding, cy + line_h / 2, ass_escape_text(place and place.title or T("web.player.info.title")),
        fs + 1, config.text_color, "00", 1.0, 4, nil, true, bolder_weight.emphasis)
    -- Close X button (top-right)
    draw_text(ass, box_x + box_w - padding - 10, cy + line_h / 2, "✕",
        fs, config.dim_text_color, "00", 1.0, 6)
    -- Store close button hit area for click detection
    state.stats_close_rect = {
        x = box_x + box_w - padding - 30,
        y = cy,
        w = 40, h = line_h
    }
    local content_top = box_y + padding + line_h + 8
    local content_bottom = box_y + box_h - padding
    local function row_is_visible(center_y, height)
        local half = height / 2
        return center_y + half >= content_top and center_y - half <= content_bottom
    end

    -- Draw sections, column by column; both columns scroll together.
    for _, column in ipairs(columns) do
        local function draw_stats_text(x, y, text, color, alignment)
            if not row_is_visible(y, line_h) then return end
            local clipped = string.format("{\\clip(%d,%d,%d,%d)\\q2}%s",
                column.left, content_top, column.right, content_bottom,
                ass_escape_text(text))
            draw_text(ass, x, y, clipped, fs, color, "00", 1.0, alignment)
        end
        cy = content_top - state.stats_scroll_offset
        for index = column.first, column.last do
            local sec = sections[index]
            cy = cy + section_gap
            -- Section header (uppercase, small, dim)
            if row_is_visible(cy + header_h / 2, header_h) then
                local heading = sec.header
                -- A channel's one column scrolls: a heading half way out is cut as its rows are.
                if place then
                    heading = string.format("{\\clip(%d,%d,%d,%d)}%s", column.left, content_top, column.right, content_bottom,
                        ass_escape_text(heading))
                end
                draw_text(ass, column.left, cy + header_h / 2, heading,
                    fs_small, config.dim_text_color, "40", 1.0, 4, nil, true, bolder_weight.badge)
            end
            cy = cy + header_h

            -- Rows
            for _, row in ipairs(sec.rows) do
                if row.stacked then
                    for _, label in ipairs(row.label_lines) do
                        draw_stats_text(column.left, cy + line_h / 2, label, config.dim_text_color, 4)
                        cy = cy + line_h
                    end
                    for _, value in ipairs(row.value_lines) do
                        draw_stats_text(column.left, cy + line_h / 2, value, config.text_color, 4)
                        cy = cy + line_h
                    end
                elseif place then
                    draw_stats_text(column.left, cy + line_h / 2, row.label, config.dim_text_color, 4)
                    if row.below then cy = cy + line_h end
                    for _, value in ipairs(row.value_lines) do
                        draw_stats_text(column.right, cy + line_h / 2, value, config.text_color, 6)
                        cy = cy + line_h
                    end
                else
                    draw_stats_text(column.left, cy + line_h / 2, row.label, config.dim_text_color, 4)
                    draw_stats_text(column.right, cy + line_h / 2, row.value, config.text_color, 6)
                    cy = cy + line_h
                end
            end
        end
    end

    if state.stats_scroll_max > 0 then
        local track_x = box_x + box_w - math.max(3, math.floor(4 * sc))
        local track_y = content_top
        local track_h = math.max(1, content_bottom - content_top)
        local visible_ratio = clamp(box_h / total_h, 0.08, 1)
        local thumb_h = math.max(math.floor(24 * sc), track_h * visible_ratio)
        local thumb_y = track_y + (track_h - thumb_h) *
            (state.stats_scroll_offset / state.stats_scroll_max)
        draw_rounded_rect(ass, track_x, thumb_y, track_x + math.max(2, math.floor(2 * sc)),
            thumb_y + thumb_h, math.max(1, math.floor(sc)), config.text_color, "90", 1.0)
    end

    -- Update overlay
    if not state.stats_overlay then
        state.stats_overlay = mp.create_osd_overlay("ass-events")
    end
    state.stats_overlay.data = ass.text
    state.stats_overlay.res_x = W
    state.stats_overlay.res_y = H
    state.stats_overlay.z = 60
    state.stats_overlay:update()
end

--------------------------------------------------------------------------------
-- Visibility / Animation
--------------------------------------------------------------------------------

local hide_osc  -- forward declaration

-- Both idle and pointer-leave timers respect the same presentation owner.
-- Re-arm while held; transport focus owns only the normal input idle period.
local function arm_osc_hide(delay)
    if state.hide_timer then state.hide_timer:kill() end
    state.hide_timer = mp.add_timeout(delay, function()
        local focus = state.controller_focus_name
        local focus_owned = focus and state.layout[focus] and hud_control_enabled(focus)
            and mp.get_time() < state.controller_focus_deadline
            and (focus:sub(1, 9) ~= "overflow_" or state.compact_menu_visible)
        if state.pause or state.dragging_seek or state.dragging_volume or state.marker_edit or state.pressed_control or focus_owned
            or (state.live_tv.on and state.live_tv.cover.on)
            or state.native_menu_request or native_dialog_active()
            or (state.compact_menu_visible and state.layout.btn_more)
            or state.subtitle_menu_visible or state.audio_menu_visible
            or state.quality_menu_visible or state.chapter_menu_visible
            or (state.mouse_in_bar and state.mouse_in_window) then
            arm_osc_hide(config.hide_timeout)
        else
            hide_osc()
        end
    end)
end

show_osc = function()
    if not state.should_tick() then return end
    state.visible = true
    state.target_alpha = 1
    if state.controller_focus_name then
        state.controller_focus_deadline = mp.get_time() + config.hide_timeout
    end
    arm_osc_hide(config.hide_timeout)
    request_tick()
end

local function dismiss_transport_menus_for_fade()
    state.pressed_control = nil
    state.compact_menu_visible = false
    state.subtitle_menu_visible = false
    state.quality_menu_visible = false
    state.audio_menu_visible = false
    state.chapter_menu_visible = false
    state.keyboard_menu_kind = nil
    state.keyboard_menu_index = -1
    state.controller_focus_name = nil
    state.controller_focus_deadline = 0
    remove_chapter_thumbnail_menu_overlays()

    for _, overlay in pairs({
        state.subtitle_menu_overlay,
        state.quality_menu_overlay,
        state.audio_menu_overlay,
        state.chapter_menu_overlay,
    }) do
        if overlay then
            overlay.data = ""
            overlay:update()
        end
    end
end

hide_osc = function()
    if state.native_menu_request or native_dialog_active() then return end
    if state.dragging_seek or state.dragging_volume or state.marker_edit then return end
    if state.pause then return end  -- Stay visible when paused
    if state.live_tv.info_told then return end  -- and while a channel's playback information is open
    -- A transport menu is part of the OSC lifecycle, not an independent
    -- always-on surface. Closing it here prevents a subtitle/audio/quality
    -- popup from remaining interactive after the controls have faded.
    dismiss_transport_menus_for_fade()
    state.visible = false
    state.intro_dismissed_key = nil
    state.target_alpha = 0
    if state.hide_timer then
        state.hide_timer:kill()
        state.hide_timer = nil
    end
end

local last_cursor_visible = nil
local function request_cursor_visibility(visible)
    -- Tell the host app whether to show the cursor (only on change). The
    -- "silo-" prefix is required: MpvPlayer.HandleClientMessage filters
    -- out everything else as host→Lua echo-backs.
    if visible == last_cursor_visible then return end
    last_cursor_visible = visible
    if visible then
        mp.commandv("script-message", "silo-cursor-visible")
    else
        mp.commandv("script-message", "silo-cursor-hidden")
    end
end

-- Forward declarations for functions defined after tick()
local check_skip_markers
local render_skip_button
local render_buffering_quality
local check_next_episode_button
local render_next_episode_button
local render_next_episode_countdown
local render_translation_buffering
local render_pause_indicator
local render_playback_wait

function state.suspend_idle_osc()
    -- Settle the HUD once so suspension cannot strand a partial fade.
    if state.tick_timer then state.tick_timer:stop() end
    if state.hide_timer then state.hide_timer:kill(); state.hide_timer = nil end
    dismiss_transport_menus_for_fade()
    local had_hud = state.current_alpha > 0
    state.visible = false
    state.current_alpha, state.target_alpha = 0, 0
    if had_hud then render_osc() end
    state.render_companion_chip()
    render_pause_indicator()
    request_cursor_visibility(true)
end

local function tick()
    if render_buffering_quality then render_buffering_quality() end
    local now = mp.get_time()
    if state.osc_disabled then
        state.last_fade_time = now
        return
    end
    -- Animate alpha
    local dt = now - state.last_fade_time
    state.last_fade_time = now

    if config.fade_duration > 0 and dt > 0 then
        local speed = dt / config.fade_duration
        if state.current_alpha < state.target_alpha then
            state.current_alpha = math.min(state.current_alpha + speed, state.target_alpha)
        elseif state.current_alpha > state.target_alpha then
            state.current_alpha = math.max(state.current_alpha - speed, state.target_alpha)
        end
    else
        state.current_alpha = state.target_alpha
    end

    state.send_marker_edge()
    -- Once the transport itself is visible it already shows Play.
    if state.pause and render_pause_indicator then render_pause_indicator() end
    -- Render
    render_osc()
    if state.live_tv.on then
        -- A channel has no markers, no next episode and no waits of the library's.
        request_cursor_visibility(state.stats_panel_rect ~= nil or state.current_alpha > 0.1)
        return
    end

    -- Refresh stats overlay ~1/sec (live bitrate, dropped frames, etc.)
    if state.stats_visible then
        state.stats_last_refresh = state.stats_last_refresh or 0
        if now - state.stats_last_refresh >= 1.0 then
            state.stats_last_refresh = now
            render_stats()
        end
    end

    check_skip_markers()
    state.render_companion_chip()

    if state.translation_buffering then
        local frame = math.floor(now * 8) % 4
        if frame ~= state.translation_spinner_frame then
            state.translation_spinner_frame = frame
            render_translation_buffering()
        end
    end


    if state.playback_loading or state.playback_buffering or state.transport_reloading then
        local frame = math.floor(now * 20) % 18
        if frame ~= state.playback_spinner_frame then
            state.playback_spinner_frame = frame
            render_playback_wait()
        end
    end

    -- The failure card owns the pointer independently of the transport fade.
    request_cursor_visibility(state.playback_failure_visible or state.current_alpha > 0.1)
end

--------------------------------------------------------------------------------
-- Input Handling
--------------------------------------------------------------------------------

local function get_mouse_pos()
    -- When embedded with wid=, mp.get_property_number("mouse-pos/x") returns -1.
    -- Mouse position is tracked via script-message "osc-mouse-move" from the host app,
    -- or updated by handle_mouse_move() when mpv's mouse_move binding fires.
    -- Try mp.get_property_native("mouse-pos") which returns a table.
    local mpos = mp.get_property_native("mouse-pos")
    if mpos and mpos.x and mpos.y and mpos.x >= 0 and mpos.y >= 0 then
        return mpos.x, mpos.y
    end
    -- Fall back to state (set by script-message or previous calls)
    return state.mouse_x, state.mouse_y
end

state.embedded_pointer = mp.get_property_number("options/wid", 0) > 0
local function handle_mouse_move()
    -- The embedded host sends client coordinates and screen-space movement.
    -- Its script message owns hover, dragging and controller focus.
    if state.embedded_pointer then return end
    if state.native_menu_request or native_dialog_active() then return end
    local mx, my = get_mouse_pos()
    if mx == nil or my == nil or mx < 0 or my < 0 then return end

    local moved = mx ~= state.mouse_x or my ~= state.mouse_y
    state.mouse_x = mx
    state.mouse_y = my
    if moved then
        state.controller_focus_name = nil
        show_osc()
    end

    -- Check if mouse is over the bar area
    compute_layout()
    local L = state.layout
    if L.bar_hit then
        state.mouse_in_bar = state.hit_hud(mx, my)
    end

    if state.skip_visible then
        local skip_rect = state.skip_rect
        local skip_hovered = skip_rect ~= nil and point_in_rect(mx, my, skip_rect)
        if skip_hovered ~= state.skip_hovered then
            state.skip_hovered = skip_hovered
            render_skip_button()
            if render_buffering_quality then render_buffering_quality() end
        end
    end

    -- Handle seek drag
    if state.dragging_seek then
        local sb = L.seek_bar
        if sb then
            local ratio = clamp((mx - sb.x1) / (sb.x2 - sb.x1), 0, 1)
            state.seek_drag_pos = ratio
        end
    end

    -- Handle volume drag
    if state.dragging_volume then
        local vb = L.volume_bar
        if vb then
            local ratio = clamp((mx - vb.x) / vb.w, 0, 1)
            state.volume_drag_val = ratio * 100
            mp.commandv("set", "volume", tostring(state.volume_drag_val))
        end
    end
    state.drag_marker_edge(mx)
    state.point_marker_cursor()
end

--------------------------------------------------------------------------------
-- Subtitle Menu
--------------------------------------------------------------------------------

-- Map language codes to display names
local function lang_name(code)
    if not code or code == "" then return T("web.languageName.unknown") end
    local localized = i18n.language_name(code)
    if localized then return localized end
    local normalized = tostring(code):lower()
    local base = normalized:match("^([^%-_]+)") or normalized
    local map = {
        en = "English", eng = "English", es = "Spanish", spa = "Spanish",
        fr = "French", fre = "French", fra = "French", de = "German", ger = "German", deu = "German",
        it = "Italian", ita = "Italian", pt = "Portuguese", por = "Portuguese",
        ru = "Russian", rus = "Russian", ja = "Japanese", jpn = "Japanese",
        ko = "Korean", kor = "Korean", zh = "Chinese", chi = "Chinese", zho = "Chinese",
        ar = "Arabic", ara = "Arabic", hi = "Hindi", hin = "Hindi",
        tr = "Turkish", tur = "Turkish", pl = "Polish", pol = "Polish",
        nl = "Dutch", dut = "Dutch", nld = "Dutch", sv = "Swedish", swe = "Swedish",
        da = "Danish", dan = "Danish", fi = "Finnish", fin = "Finnish",
        no = "Norwegian", nob = "Norwegian", nor = "Norwegian",
        cs = "Czech", cze = "Czech", ces = "Czech", hu = "Hungarian", hun = "Hungarian",
        ro = "Romanian", rum = "Romanian", ron = "Romanian",
        bg = "Bulgarian", bul = "Bulgarian", hr = "Croatian", hrv = "Croatian",
        sk = "Slovak", slo = "Slovak", slk = "Slovak",
        sl = "Slovenian", slv = "Slovenian",
        el = "Greek", gre = "Greek", ell = "Greek", he = "Hebrew", heb = "Hebrew",
        th = "Thai", tha = "Thai", vi = "Vietnamese", vie = "Vietnamese",
        id = "Indonesian", ind = "Indonesian", uk = "Ukrainian", ukr = "Ukrainian",
        ms = "Malay", may = "Malay", msa = "Malay",
        ta = "Tamil", tam = "Tamil", te = "Telugu", tel = "Telugu",
        bn = "Bengali", ben = "Bengali", fa = "Persian", per = "Persian", fas = "Persian",
    }
    return map[normalized] or map[base] or (tostring(code):sub(1,1):upper() .. tostring(code):sub(2))
end

-- Source badge sort priority
local function source_priority(src)
    if src == "external" then return 0 end
    if src == "downloaded" then return 1 end
    return 2  -- embedded
end

-- Capitalize first letter
capitalize = function(s)
    if not s or s == "" then return "" end
    return s:sub(1,1):upper() .. s:sub(2)
end

-- Explicit manual preference intent; property observers/remote commands never persist.
local function set_subtitle_offset_ms(milliseconds)
    if not state.subtitle_preferences_loaded then return end
    local bounded = clamp(math.floor(milliseconds + 0.5), -10000, 10000)
    mp.set_property_number("sub-delay", bounded / 1000)
    mp.commandv("script-message", "silo-subtitle-offset", tostring(bounded))
end

local function render_subtitle_menu()
    if not state.subtitle_menu_visible then
        state.subtitle_sync_menu_open = false
        if state.subtitle_menu_overlay then
            state.subtitle_menu_overlay.data = ""
            state.subtitle_menu_overlay:update()
        end
        state.subtitle_menu_items = {}
        return
    end
    if not state.subtitle_sync_menu_open then
        state.subtitle_sync_menu_open = true
        mp.commandv("script-message", "silo-subtitle-sync-refresh")
    end

    update_osd_dimensions()
    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height

    local sc = ui_scale()
    local fs = math.floor(config.stats_font_size * sc)
    local fs_small = math.max(math.floor((config.stats_font_size - 2) * sc), 10)
    local padding = math.floor(config.stats_padding * sc)
    local item_h = math.floor((config.stats_line_height + 4) * sc)
    local track_item_h = math.floor((config.stats_line_height + 16) * sc)
    local menu_w = math.min(math.floor(340 * sc), math.max(120, W - 20))

    compute_layout()
    local L = state.layout

    -- Sort tracks by source priority
    local sorted = {}
    for _, t in ipairs(state.subtitle_tracks) do
        table.insert(sorted, t)
    end
    table.sort(sorted, function(a, b)
        return source_priority(a.source or "embedded") < source_priority(b.source or "embedded")
    end)

    -- Keep the popup on-screen even when a file exposes dozens of embedded
    -- subtitle tracks. The wheel moves the bounded track window while the
    -- fixed actions remain reachable at the bottom.
    local selected_sync = nil
    for _, entry in ipairs(state.subtitle_sync or {}) do
        if entry.index == state.active_subtitle then selected_sync = entry; break end
    end
    local sync_rows = 0
    if selected_sync then
        if selected_sync.status and selected_sync.status ~= "" then sync_rows = sync_rows + 2 end
        if selected_sync.sync then sync_rows = sync_rows + 1 end
        if selected_sync.reset then sync_rows = sync_rows + 1 end
        if selected_sync.reload then sync_rows = sync_rows + 1 end
    end
    local action_count = (state.subtitle_ai_mode and 4 or 3) + sync_rows
    -- Keep the entire popup above the seek bar's pointer target. Deriving the
    -- track window from the screen height alone can make a clamped popup cover
    -- the timeline on shorter/windowed playback surfaces.
    local menu_bottom = (L.seek_bar and L.seek_bar.y or
        (L.btn_cc and L.btn_cc.y or H - math.floor(config.hud_height * sc)))
        - math.floor(8 * sc)
    -- Sync adds fixed controls below the track window. Fit the minimum popup
    -- (one track plus every fixed action) above the seek rail on short windows.
    -- This changes only the submenu's scale, never transport hit coordinates.
    local minimum_height = padding * 2 + item_h + 4 + track_item_h
        + 8 + action_count * item_h + 8
    local available_height = math.max(1, menu_bottom - math.floor(10 * sc))
    if minimum_height > available_height then
        local fixed_gap_height = 4 + 8 + 8
        sc = sc * math.max(1, available_height - fixed_gap_height) / math.max(1, minimum_height - fixed_gap_height)
        fs = math.max(9, math.floor(config.stats_font_size * sc))
        fs_small = math.max(9, math.floor((config.stats_font_size - 2) * sc))
        padding = math.floor(config.stats_padding * sc)
        item_h = math.floor((config.stats_line_height + 4) * sc)
        track_item_h = math.floor((config.stats_line_height + 16) * sc)
        menu_w = math.min(math.floor(340 * sc), math.max(120, W - 20))
    end
    local fixed_height = padding * 2 + item_h + 4 + 8
        + action_count * item_h + 8
    local max_visible_tracks = math.max(1,
        math.floor((menu_bottom - math.floor(10 * sc) - fixed_height) / track_item_h))
    max_visible_tracks = math.min(max_visible_tracks, 8)
    local max_first = math.max(1, #sorted - max_visible_tracks + 1)
    local first = clamp(state.subtitle_menu_offset or 1, 1, max_first)
    local last = math.min(#sorted, first + max_visible_tracks - 1)
    state.subtitle_menu_offset = first
    local visible_tracks = math.max(0, last - first + 1)
    local menu_h = padding * 2 + item_h + 4 + (visible_tracks * track_item_h)
        + 8 + (action_count * item_h) + 8

    -- Position: above the seek bar, horizontally anchored to the CC button.
    local menu_x = W - padding - menu_w - 40
    local menu_y = menu_bottom - menu_h
    if L.btn_cc then
        menu_x = L.btn_cc.x - menu_w / 2
    end
    -- Clamp to screen
    if menu_x < 10 then menu_x = 10 end
    if menu_x + menu_w > W - 10 then menu_x = W - menu_w - 10 end
    if menu_y < 10 then menu_y = 10 end

    -- WebUI uses bg-black/90 for this popup. ASS alpha is inverse opacity,
    -- so 1A is approximately 90% opaque and keeps labels readable over video.
    draw_rounded_rect(ass, menu_x, menu_y, menu_x + menu_w, menu_y + menu_h,
        8, "000000", "1A", 1.0)

    local cy = menu_y + padding
    state.subtitle_menu_items = {}

    -- "Off" option
    local off_active = (state.active_subtitle < 0)
    local off_color = off_active and config.text_color or config.dim_text_color
    if state.keyboard_menu_kind == "subtitles" and state.keyboard_menu_index == 1 then
        draw_rounded_rect(ass, menu_x + 2, cy, menu_x + menu_w - 2, cy + item_h,
            4, config.text_color, "E6", 1.0)
    end
    if off_active then
        draw_text(ass, menu_x + padding, cy + item_h / 2, "✓",
            fs, config.text_color, "00", 1.0, 4)
    end
    draw_text(ass, menu_x + padding + math.floor(24 * sc), cy + item_h / 2, "Off",
        fs, off_color, "00", 1.0, 4, nil, false, off_active and bolder_weight.label)
    table.insert(state.subtitle_menu_items, {
        x = menu_x, y = cy, w = menu_w, h = item_h, action = "off"
    })
    cy = cy + item_h + 4  -- divider space

    -- Track items
    for i = first, last do
        local track = sorted[i]
        local keyboard_index = i - first + 2
        local is_active = (track.index == state.active_subtitle)
        local text_color = is_active and config.text_color or config.dim_text_color
        if state.keyboard_menu_kind == "subtitles"
            and state.keyboard_menu_index == keyboard_index then
            draw_rounded_rect(ass, menu_x + 2, cy, menu_x + menu_w - 2,
                cy + track_item_h, 4, config.text_color, "E6", 1.0)
        end

        -- Checkmark
        if is_active then
            draw_text(ass, menu_x + padding, cy + item_h / 2, "✓",
                fs, config.text_color, "00", 1.0, 4)
        end

        -- Language name and WebUI-style codec/source badges.
        local display = lang_name(track.language or "")
        if track.unplayable then display = display .. " (Unavailable)" end
        local text_y = cy + track_item_h / 2
        local detail = track.label or ""
        local detail_lower = detail:lower()
        local codec_lower = tostring(track.codec or ""):lower()
        local has_detail = detail ~= ""
            and detail ~= track.language
            and detail ~= display
            and detail_lower ~= codec_lower
            and detail_lower ~= ("." .. codec_lower)
        if has_detail then text_y = text_y - math.floor(7 * sc) end
        draw_text(ass, menu_x + padding + math.floor(24 * sc), text_y, ass_escape_text(display),
            fs, text_color, "00", 1.0, 4, nil, false, is_active and bolder_weight.label)

        -- Raw source ids select catalog badges; "AI GENERATED" is native-only.
        local source_labels = {
            embedded = "web.subtitles.menu.source.embedded", external = "web.subtitles.menu.source.external",
            downloaded = "web.subtitles.menu.source.downloaded",
        }
        local source_key = source_labels[track.source or "embedded"]
        local source_badge = source_key and i18n.upper(source_key)
            or (track.source == "ai_generated" or track.source == "generated") and "AI GENERATED"
            or string.upper(capitalize(track.source or "embedded"))
        local codec_badge = string.upper(track.codec or "")
        local badge = codec_badge ~= "" and (codec_badge .. "  " .. source_badge) or source_badge
        draw_text(ass, menu_x + menu_w - padding, text_y, ass_escape_text(badge),
            fs_small, config.dim_text_color, "40", 1.0, 6, nil, false, bolder_weight.label)

        if has_detail then
            local max_detail = 42
            detail = ass_escape_text(truncate_chars(detail, max_detail))
            draw_text(ass, menu_x + padding + math.floor(24 * sc),
                cy + track_item_h / 2 + math.floor(9 * sc), detail,
                fs_small, config.dim_text_color, "58", 1.0, 4, nil, false, bolder_weight.secondary)
        end

        table.insert(state.subtitle_menu_items, {
            x = menu_x, y = cy, w = menu_w, h = track_item_h,
            action = "select", index = track.index, disabled = track.unplayable == true
        })
        cy = cy + track_item_h
    end

    cy = cy + 4  -- divider space
    local keyboard_row = 1 + visible_tracks
    if selected_sync then
        if selected_sync.status and selected_sync.status ~= "" then
            local lines = wrap_display_text(selected_sync.status, 42, 2)
            for n, line in ipairs(lines) do
                draw_text(ass, menu_x + padding, cy + (n - 0.5) * item_h,
                    ass_escape_text(line), fs_small, config.dim_text_color, "38", 1.0, 4)
            end
            cy = cy + item_h * 2
        end
        for _, action in ipairs({
            { name = "sync", show = selected_sync.sync, label = T(selected_sync.busy and "web.subtitles.menu.syncing" or "web.subtitles.menu.syncToAudio") },
            { name = "reset_timing", show = selected_sync.reset, label = T("web.subtitles.menu.resetTiming") },
            { name = "sync_reload", show = selected_sync.reload, label = "Reload sync status" },
        }) do
            if action.show then
                keyboard_row = keyboard_row + 1
                if state.keyboard_menu_kind == "subtitles" and state.keyboard_menu_index == keyboard_row then
                    draw_rounded_rect(ass, menu_x + 2, cy, menu_x + menu_w - 2, cy + item_h, 4, config.text_color, "E6", 1.0)
                end
                draw_text(ass, menu_x + padding, cy + item_h / 2, ass_escape_text(action.label),
                    fs_small, config.text_color, selected_sync.busy and action.name ~= "sync_reload" and "A0" or "00", 1.0, 4)
                table.insert(state.subtitle_menu_items, { x = menu_x, y = cy, w = menu_w, h = item_h,
                    action = action.name, key = selected_sync.key, disabled = selected_sync.busy and action.name ~= "sync_reload" })
                cy = cy + item_h
            end
        end
    end

    -- WebUI delay rail: label, minus, current value, plus, and reset in one row.
    local delay_ms = math.floor((mp.get_property_number("sub-delay") or 0) * 1000 + 0.5)
    local delay_alpha = state.active_subtitle >= 0 and state.subtitle_preferences_loaded and "38" or "A0"
    -- "SAVING" is native-only: the catalog has no saving-state word for this rail.
    draw_text(ass, menu_x + padding, cy + item_h / 2, not state.subtitle_preferences_loaded and ass_escape_text(i18n.upper("common.loading"))
        or state.subtitle_preferences_pending and "SAVING" or ass_escape_text(i18n.upper("web.subtitles.menu.delay")),
        fs_small, config.dim_text_color, "58", 1.0, 4, nil, true, bolder_weight.badge)
    local minus_x = menu_x + menu_w - math.floor(196 * sc)
    local value_x = menu_x + menu_w - math.floor(139 * sc)
    local plus_x = menu_x + menu_w - math.floor(94 * sc)
    local reset_x = menu_x + menu_w - math.floor(52 * sc)
    draw_text(ass, minus_x, cy + item_h / 2, "−", fs, config.text_color, delay_alpha, 1.0, 5)
    draw_text(ass, value_x, cy + item_h / 2, ass_escape_text(TF("web.subtitles.menu.delayValue", { delay = string.format("%+d", delay_ms) })),
        fs_small, config.text_color, delay_alpha, 1.0, 5, "Consolas", false)
    draw_text(ass, plus_x, cy + item_h / 2, "+", fs, config.text_color, delay_alpha, 1.0, 5)
    draw_text(ass, reset_x, cy + item_h / 2, ass_escape_text(truncate_display_text(T("web.subtitles.menu.resetDelay"), math.floor(52 * sc), fs_small)), fs_small,
        config.dim_text_color, delay_ms ~= 0 and delay_alpha or "A0", 1.0, 5)
    if state.active_subtitle >= 0 and state.subtitle_preferences_loaded then
        keyboard_row = keyboard_row + 1
        if state.keyboard_menu_kind == "subtitles"
            and state.keyboard_menu_index == keyboard_row then
            draw_rounded_rect(ass, minus_x - math.floor(16 * sc), cy,
                minus_x + math.floor(16 * sc), cy + item_h,
                4, config.text_color, "E6", 1.0)
        end
        table.insert(state.subtitle_menu_items, {
            x = minus_x - math.floor(16 * sc), y = cy, w = math.floor(32 * sc), h = item_h,
            action = "delay", delta = -0.1
        })
        keyboard_row = keyboard_row + 1
        if state.keyboard_menu_kind == "subtitles"
            and state.keyboard_menu_index == keyboard_row then
            draw_rounded_rect(ass, plus_x - math.floor(16 * sc), cy,
                plus_x + math.floor(16 * sc), cy + item_h,
                4, config.text_color, "E6", 1.0)
        end
        table.insert(state.subtitle_menu_items, {
            x = plus_x - math.floor(16 * sc), y = cy, w = math.floor(32 * sc), h = item_h,
            action = "delay", delta = 0.1
        })
        if delay_ms ~= 0 then
            keyboard_row = keyboard_row + 1
            if state.keyboard_menu_kind == "subtitles"
                and state.keyboard_menu_index == keyboard_row then
                draw_rounded_rect(ass, reset_x - math.floor(28 * sc), cy,
                    reset_x + math.floor(28 * sc), cy + item_h,
                    4, config.text_color, "E6", 1.0)
            end
            table.insert(state.subtitle_menu_items, {
                x = reset_x - math.floor(28 * sc), y = cy, w = math.floor(56 * sc), h = item_h,
                action = "delay_reset"
            })
        end
    end
    cy = cy + item_h + 4

    keyboard_row = keyboard_row + 1
    if state.keyboard_menu_kind == "subtitles"
        and state.keyboard_menu_index == keyboard_row then
        draw_rounded_rect(ass, menu_x + 2, cy, menu_x + menu_w - 2,
            cy + item_h, 4, config.text_color, "E6", 1.0)
    end
    draw_text(ass, menu_x + padding + math.floor(24 * sc), cy + item_h / 2, ass_escape_text(T("web.subtitles.menu.addSubtitles")),
        fs, config.dim_text_color, "00", 1.0, 4)
    table.insert(state.subtitle_menu_items, {
        x = menu_x, y = cy, w = menu_w, h = item_h, action = "search"
    })
    cy = cy + item_h

    if state.subtitle_ai_mode then
        keyboard_row = keyboard_row + 1
        if state.keyboard_menu_kind == "subtitles"
            and state.keyboard_menu_index == keyboard_row then
            draw_rounded_rect(ass, menu_x + 2, cy, menu_x + menu_w - 2,
                cy + item_h, 4, config.text_color, "E6", 1.0)
        end
        draw_text(ass, menu_x + padding + math.floor(24 * sc), cy + item_h / 2,
            ass_escape_text(state.subtitle_ai_mode == "generate" and T("web.subtitles.menu.generateWithAi")
                or T("web.subtitles.menu.translateWithAi")), fs, config.dim_text_color, "00", 1.0, 4)
        table.insert(state.subtitle_menu_items, {
            x = menu_x, y = cy, w = menu_w, h = item_h, action = "ai"
        })
        cy = cy + item_h
    end

    keyboard_row = keyboard_row + 1
    if state.keyboard_menu_kind == "subtitles"
        and state.keyboard_menu_index == keyboard_row then
        draw_rounded_rect(ass, menu_x + 2, cy, menu_x + menu_w - 2,
            cy + item_h, 4, config.text_color, "E6", 1.0)
    end
    draw_text(ass, menu_x + padding + math.floor(24 * sc), cy + item_h / 2, ass_escape_text(T("web.subtitles.menu.appearance")),
        fs, config.dim_text_color, "00", 1.0, 4)
    table.insert(state.subtitle_menu_items, {
        x = menu_x, y = cy, w = menu_w, h = item_h, action = "appearance"
    })

    -- Update overlay
    if not state.subtitle_menu_overlay then
        state.subtitle_menu_overlay = mp.create_osd_overlay("ass-events")
    end
    state.subtitle_menu_overlay.data = ass.text
    state.subtitle_menu_overlay.res_x = W
    state.subtitle_menu_overlay.res_y = H
    state.subtitle_menu_overlay.z = 70
    state.subtitle_menu_overlay:update()
end

--------------------------------------------------------------------------------
-- Quality Menu
--------------------------------------------------------------------------------

local function render_quality_menu(wheel)
    if not state.quality_menu_visible then
        if state.quality_menu_overlay then
            state.quality_menu_overlay.data = ""
            state.quality_menu_overlay:update()
        end
        state.quality_menu_items, state.quality_menu_rows, state.quality_menu_scroll = {}, {}, 0
        return
    end

    update_osd_dimensions()
    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height

    local sc = ui_scale()
    local fs = math.floor(config.stats_font_size * sc)
    local fs_small = math.max(math.floor((config.stats_font_size - 2) * sc), 10)
    local padding = math.floor(config.stats_padding * sc)
    local item_h = math.floor((config.stats_line_height + 4) * sc)
    local menu_w = math.min(math.floor(280 * sc), math.max(120, W - 20))

    local qi = state.quality_info
    local versions = state.watch_party and {} or ((qi and qi.versions) or {})
    local active_file_id = (qi and qi.active_file_id) or 0
    local requested_file_id = (qi and qi.requested_file_id) or active_file_id
    local has_versions = #versions > 1
    local heading_h = math.floor(24 * sc)
    local tiers = visible_quality_tiers()

    -- A source file's name is never cut: "Extended Cut · 1080p HEVC · Part 2" takes
    -- the lines it needs beside its status, and its row grows with them.
    local label_x = padding + math.floor(24 * sc)
    local line_h = math.floor((config.stats_line_height - 2) * sc)
    -- Keyboard indices cover all choices, not just the visible pointer targets.
    local rows, content_h = {}, has_versions and heading_h or 0
    for _, ver in ipairs(has_versions and versions or {}) do
        local active = ver.file_id == active_file_id
        local status = active and T("web.player.quality.versionPlaying")
            or (ver.file_id == requested_file_id and T("web.player.quality.versionRequested") or "")
        local room = menu_w - label_x - padding
        local status_w = status ~= "" and math.ceil(state.live_tv.measure(status, fs_small, false, bolder_weight.secondary) + 8 * sc) or 0
        local stacked = room - status_w < 2 * fs
        if not stacked then room = room - status_w end
        local lines = state.live_tv.wrap(ver.label or ver.resolution or "Unknown", room, fs, false, active and bolder_weight.label)
        local height = item_h + math.max(0, #lines - 1) * line_h + (stacked and line_h or 0)
        table.insert(rows, { action = "version", file_id = ver.file_id, top = content_h, h = height,
            active = active, status = status, stacked = stacked, lines = lines, room = room })
        content_h = content_h + height
    end

    local separator = content_h
    if has_versions then content_h = content_h + 8 + heading_h end
    for _, tier in ipairs(tiers) do
        table.insert(rows, { action = "quality", tier_id = tier.id, top = content_h, h = item_h,
            active = tier.id == state.active_quality, status = tier.sublabel, lines = { tier.label } })
        content_h = content_h + item_h
    end
    state.quality_menu_rows = rows
    local view_h = math.min(content_h, math.max(1, H - 20 - 2 * padding))
    local menu_h = view_h + 2 * padding
    local scroll = clamp(state.quality_menu_scroll, 0, content_h - view_h)
    local focus = state.keyboard_menu_kind == "quality" and rows[state.keyboard_menu_index]
    if wheel then
        local offset = clamp(scroll + wheel * item_h, 0, content_h - view_h)
        if offset ~= scroll and focus and (focus.top < offset or focus.top + focus.h > offset + view_h) then
            focus, state.keyboard_menu_index = nil, -1
        end
        scroll = offset
    elseif focus then
        -- A row taller than the viewport starts at its first line; the wheel can reveal the rest.
        scroll = clamp(scroll, focus.top + math.min(focus.h, view_h) - view_h, focus.top)
        if focus == rows[1] and focus.top + focus.h <= view_h then scroll = 0 end
    end
    state.quality_menu_scroll = scroll

    -- Position above the quality button
    compute_layout()
    local L = state.layout
    local menu_x = W / 2 - menu_w / 2
    local menu_y = H - math.floor(config.hud_height * sc) - menu_h - math.floor(10 * sc)
    if L.btn_quality then
        menu_x = L.btn_quality.x + L.btn_quality.w - menu_w
    end
    if menu_x < 10 then menu_x = 10 end
    if menu_x + menu_w > W - 10 then menu_x = W - menu_w - 10 end
    if menu_y < 10 then menu_y = 10 end

    -- QualityMenu.tsx uses the same bg-black/90 surface as the other
    -- transport menus. ASS alpha is inverse opacity.
    draw_rounded_rect(ass, menu_x, menu_y, menu_x + menu_w, menu_y + menu_h,
        8, "000000", "1A", 1.0)

    local top, bottom = menu_y + padding, menu_y + padding + view_h
    local origin = top - scroll
    local function clip(right)
        return string.format("{\\clip(%d,%d,%d,%d)}", menu_x, top, right or menu_x + menu_w, bottom)
    end
    local viewport = clip()
    state.quality_menu_items = {}
    if has_versions then
        local function heading(y, key)
            if y < bottom and y + heading_h > top then
                draw_text(ass, menu_x + padding, y + heading_h / 2, viewport .. ass_escape_text(i18n.upper(key)),
                    fs_small, config.dim_text_color, "58", 1.0, 4, nil, true, bolder_weight.badge)
            end
        end
        heading(origin, "web.player.quality.version")
        local line_y = origin + separator + 4
        if line_y >= top and line_y < bottom then
            draw_rect(ass, menu_x + padding, line_y, menu_x + menu_w - padding, line_y + 1,
                config.dim_text_color, "60", 1.0)
        end
        heading(line_y + 4, "web.player.quality.title")
    end

    for _, row in ipairs(rows) do
        local cy = origin + row.top
        local first, last = math.max(top, cy), math.min(bottom, cy + row.h)
        if first < last then
            if row == focus then
                draw_rounded_rect(ass, menu_x + 2, first, menu_x + menu_w - 2, last, 4, config.text_color, "E6", 1.0)
            end
            if row.active then
                draw_text(ass, menu_x + padding, cy + row.h / 2, viewport .. "\226\156\147",
                    fs, config.text_color, "00", 1.0, 4)
            end
            local requested = row.action == "version" and row.file_id == requested_file_id
            local text_color = (row.active or requested) and config.text_color or config.dim_text_color
            local column = row.room and clip(menu_x + label_x + row.room) or viewport
            for index, line in ipairs(row.lines) do
                local y = cy + item_h / 2 + (index - 1) * line_h
                if y + item_h / 2 > top and y - item_h / 2 < bottom then
                    draw_text(ass, menu_x + label_x, y, column .. ass_escape_text(line),
                        fs, text_color, "00", 1.0, 4, nil, false, row.active and bolder_weight.label)
                end
            end
            if row.status and row.status ~= "" then
                local y = row.stacked and cy + row.h - item_h / 2 or cy + row.h / 2
                draw_text(ass, menu_x + menu_w - padding, y, viewport .. ass_escape_text(row.status),
                    fs_small, config.dim_text_color, "40", 1.0, 6, nil, false, bolder_weight.secondary)
            end
            table.insert(state.quality_menu_items, {
                x = menu_x, y = first, w = menu_w, h = last - first,
                action = row.action, file_id = row.file_id, tier_id = row.tier_id
            })
        end
    end

    -- Update overlay
    if not state.quality_menu_overlay then
        state.quality_menu_overlay = mp.create_osd_overlay("ass-events")
    end
    state.quality_menu_overlay.data = ass.text
    state.quality_menu_overlay.res_x = W
    state.quality_menu_overlay.res_y = H
    state.quality_menu_overlay.z = 70
    state.quality_menu_overlay:update()
end

--------------------------------------------------------------------------------
-- Notice Overlay (admin messages via WebSocket)
--------------------------------------------------------------------------------

local function render_subtitle_sync_notice()
    local data = state.subtitle_sync_notice
    if not data or not data.title or state.osc_disabled then
        if state.subtitle_sync_overlay then state.subtitle_sync_overlay.data = ""; state.subtitle_sync_overlay:update() end
        return
    end
    update_osd_dimensions()
    local W, sc = state.osd_width, ui_scale()
    local width, pad, line_h = math.min(math.floor(360 * sc), W - 24), math.floor(16 * sc), math.floor(22 * sc)
    local x, y = W - width - math.floor(16 * sc), math.floor(24 * sc)
    local lines = wrap_display_text(data.detail or "", math.max(18, math.floor((width - pad * 2) / (7 * sc))), 3)
    local percent = data.tone == "progress" and tonumber(data.percent)
    local height = pad * 2 + line_h * (1 + #lines) + (percent and math.floor(12 * sc) or 0)
    local ass = assdraw.ass_new()
    draw_rounded_rect(ass, x, y, x + width, y + height, 12 * sc, "141414", "18", 1.0)
    draw_text(ass, x + pad, y + pad + line_h / 2, ass_escape_text(data.title), math.floor(14 * sc),
        config.text_color, "00", 1.0, 4, nil, true, bolder_weight.emphasis)
    for n, line in ipairs(lines) do
        draw_text(ass, x + pad, y + pad + line_h * (n + 0.5), ass_escape_text(line), math.floor(12 * sc),
            config.dim_text_color, "18", 1.0, 4, nil, false, bolder_weight.secondary)
    end
    if percent then
        local bar_y = y + height - pad / 2
        draw_rounded_rect(ass, x + pad, bar_y, x + width - pad, bar_y + 3 * sc, sc, "555555", "00", 1.0)
        draw_rounded_rect(ass, x + pad, bar_y, x + pad + (width - pad * 2) * clamp(percent, 0, 100) / 100,
            bar_y + 3 * sc, sc, config.text_color, "00", 1.0)
    end
    if not state.subtitle_sync_overlay then state.subtitle_sync_overlay = mp.create_osd_overlay("ass-events") end
    state.subtitle_sync_overlay.data, state.subtitle_sync_overlay.res_x, state.subtitle_sync_overlay.res_y = ass.text, W, state.osd_height
    state.subtitle_sync_overlay.z = 81
    state.subtitle_sync_overlay:update()
end

local function buffering_quality_obscured()
    return state.skip_visible or state.next_ep_countdown_active or state.playback_failure_visible
end

render_buffering_quality = function()
    local obscured = buffering_quality_obscured() == true
    if state.buffering_obscured ~= obscured then
        state.buffering_obscured = obscured
        mp.commandv("script-message", "silo-buffering-obscured", tostring(obscured))
    end
    local render_key = tostring(osc_locale.generation) .. ":" .. tostring(state.buffering_quality_pill) .. ":" .. tostring(state.osc_disabled)
        .. ":" .. tostring(obscured) .. ":" .. tostring(state.buffering_quality_focus)
        .. ":" .. tostring(state.osd_width) .. ":" .. tostring(state.osd_height)
    if state.buffering_quality_render_key == render_key then return end
    state.buffering_quality_render_key = render_key
    state.buffering_quality_actions = {}
    local pill = state.buffering_quality_pill
    if not pill or state.osc_disabled or obscured then
        if state.buffering_quality_overlay then
            state.buffering_quality_overlay.data = ""
            state.buffering_quality_overlay:update()
        end
        return
    end
    update_osd_dimensions()
    local W, H, sc = state.osd_width, state.osd_height, ui_scale()
    local width = math.min(math.floor(440 * sc), W - math.floor(24 * sc))
    local height = math.floor(106 * sc)
    local x, y = W - width - math.floor(12 * sc), H - height - math.floor(105 * sc)
    local ass = assdraw.ass_new()
    draw_rounded_rect(ass, x, y, x + width, y + height, math.floor(10 * sc), "171717", "10", 1.0)
    local title = T(pill == "prompt" and "bufferingQuality.prompt.title"
        or pill == "cant_lower" and "bufferingQuality.cantLower"
        or "bufferingQuality.lowered")
    draw_text(ass, x + math.floor(16 * sc), y + math.floor(24 * sc),
        ass_escape_text(truncate_display_text(title, width - math.floor(32 * sc), math.floor(16 * sc))),
        math.floor(16 * sc), config.text_color, "00", 1.0, 4, nil, true, bolder_weight.emphasis)
    local function action(name, text, left, button_width)
        local top, h = y + math.floor(54 * sc), math.floor(36 * sc)
        local focused = (state.buffering_quality_focus or 1) == #state.buffering_quality_actions + 1
        draw_rounded_rect(ass, left, top, left + button_width, top + h, math.floor(6 * sc),
            focused and config.accent_color or "404040", "10", 1.0)
        draw_text(ass, left + button_width / 2, top + h / 2, ass_escape_text(truncate_display_text(text, button_width - math.floor(8 * sc), math.floor(14 * sc))),
            math.floor(14 * sc), config.text_color, "00", 1.0, 5, nil, false, bolder_weight.label)
        table.insert(state.buffering_quality_actions, {x = left, y = top, w = button_width, h = h, action = name})
    end
    if pill == "prompt" then
        local bw = math.floor((width - 44 * sc) / 2)
        action("lower", T("bufferingQuality.prompt.lower"), x + math.floor(16 * sc), bw)
        action("keep", T("bufferingQuality.prompt.keep"), x + math.floor(28 * sc) + bw, bw)
    elseif pill == "undo" then
        action("restore", T("bufferingQuality.restore"), x + math.floor(16 * sc), math.min(width - 32 * sc, 190 * sc))
    end
    state.buffering_quality_overlay = state.buffering_quality_overlay or mp.create_osd_overlay("ass-events")
    local overlay = state.buffering_quality_overlay
    overlay.data, overlay.res_x, overlay.res_y, overlay.z = ass.text, W, H, 85
    overlay:update()
end

local function buffering_quality_action(action)
    if not state.buffering_quality_pill or buffering_quality_obscured() then return false end
    mp.commandv("script-message", "silo-buffering-" .. action)
    return true
end

local function move_buffering_quality_focus()
    if not state.buffering_quality_pill or buffering_quality_obscured() then return false end
    local count = #(state.buffering_quality_actions or {})
    if count == 0 then return false end
    state.buffering_quality_focus = (state.buffering_quality_focus or 1) % count + 1
    render_buffering_quality()
    return true
end

local function render_notice()
    if state.osc_disabled or not state.notice_visible then
        if state.notice_overlay then
            state.notice_overlay.data = ""
            state.notice_overlay:update()
        end
        return
    end

    update_osd_dimensions()
    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height

    local sc = ui_scale()
    local fs = math.floor(14 * sc)
    local padding_x = math.floor(20 * sc)
    local padding_y = math.floor(16 * sc)
    local box_w = math.min(math.floor(576 * sc), W - math.floor(32 * sc))
    local box_x = (W - box_w) / 2
    local box_y = math.floor(80 * sc)
    local line_h = math.floor(24 * sc)
    local title_h = state.notice_title ~= "" and math.floor(20 * sc) or 0
    local title_gap = title_h > 0 and math.floor(4 * sc) or 0
    local max_chars = math.max(20, math.floor((box_w - padding_x * 2) / math.max(1, fs * 0.56)))
    local message_lines = wrap_display_text(state.notice_message, max_chars, 3)
    local box_h = padding_y * 2 + title_h + title_gap + #message_lines * line_h

    -- PlaybackNoticeOverlay.tsx uses amber-500/15 + amber-400/50 for warning
    -- and sky-500/15 + sky-400/50 for info. Error notices use warning chrome.
    local warning = state.notice_tone == "warning" or state.notice_tone == "error"
    local bg_color = warning and "0B9EF5" or "E9A50E"
    local border_color = warning and "24BFFB" or "F8BD38"
    local radius = math.max(2, math.floor(16 * sc))
    draw_rounded_rect(ass, box_x, box_y, box_x + box_w, box_y + box_h,
        radius, border_color, "80", 1.0)
    draw_rounded_rect(ass, box_x + 1, box_y + 1, box_x + box_w - 1, box_y + box_h - 1,
        math.max(1, radius - 1), bg_color, "D9", 1.0)

    local text_y = box_y + padding_y
    if title_h > 0 then
        draw_text(ass, box_x + padding_x, text_y + title_h / 2, ass_escape_text(state.notice_title),
            fs, config.text_color, "00", 1.0, 4, nil, true, bolder_weight.emphasis)
        text_y = text_y + title_h + title_gap
    end
    for _, line in ipairs(message_lines) do
        draw_text(ass, box_x + padding_x, text_y + line_h / 2,
            ass_escape_text(line), fs, config.text_color, "26", 1.0, 4, nil, false, bolder_weight.secondary)
        text_y = text_y + line_h
    end

    -- Update overlay
    if not state.notice_overlay then
        state.notice_overlay = mp.create_osd_overlay("ass-events")
    end
    state.notice_overlay.data = ass.text
    state.notice_overlay.res_x = W
    state.notice_overlay.res_y = H
    state.notice_overlay.z = 80  -- above everything
    state.notice_overlay:update()
end

local function show_notice(title, message, tone)
    state.notice_title = title or ""
    state.notice_message = message or ""
    state.notice_tone = tone or "info"
    state.notice_visible = true
    render_notice()

    -- Auto-dismiss after 8 seconds
    if state.notice_timer then
        state.notice_timer:kill()
    end
    state.notice_timer = mp.add_timeout(8, function()
        state.notice_visible = false
        render_notice()
        state.notice_timer = nil
    end)
end

--------------------------------------------------------------------------------
-- Persistent Playback Failure Overlay
--------------------------------------------------------------------------------

-- The failure card's actions, left to right. The host offers "Switch to
-- Automatic" (desktop-only wording, no catalog key) for a direct_only stop.
function state.playback_failure_action_names()
    local names = {}
    if state.playback_failure_switch_automatic then table.insert(names, "switch_automatic") end
    if state.playback_failure_can_retry then table.insert(names, "retry") end
    table.insert(names, "exit")
    return names
end

local function render_playback_failure()
    if not state.playback_failure_visible then
        state.playback_failure_actions = {}
        state.playback_failure_rect = nil
        if state.playback_failure_overlay then
            state.playback_failure_overlay.data = ""
            state.playback_failure_overlay:update()
        end
        return
    end

    -- The card is rendered on demand, even when the idle HUD timer is stopped.
    request_cursor_visibility(true)
    update_osd_dimensions()
    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height
    local sc = ui_scale()
    local box_w = math.min(math.floor(620 * sc), W - math.floor(40 * sc))
    local padding = math.floor(28 * sc)
    local title_fs = math.floor(22 * sc)
    local body_fs = math.floor(15 * sc)
    local line_h = math.floor(25 * sc)
    local max_chars = math.max(24, math.floor((box_w - padding * 2) / math.max(1, body_fs * 0.55)))
    local lines = wrap_display_text(state.playback_failure_message, max_chars, 5)
    local button_h = math.floor(42 * sc)
    local button_gap = math.floor(12 * sc)
    local button_w = math.floor(128 * sc)
    local switch_w = math.floor(184 * sc)
    local names = state.playback_failure_action_names()
    local function width_of(name) return name == "switch_automatic" and switch_w or button_w end
    local function row_width(row)
        local total = 0
        for i, name in ipairs(row) do total = total + width_of(name) + (i > 1 and button_gap or 0) end
        return total
    end
    -- A card too narrow for one row puts Switch to Automatic on its own row above the others.
    local stacked = names[1] == "switch_automatic" and row_width(names) > box_w - padding * 2
    local box_h = padding * 2 + math.floor(32 * sc) + math.floor(12 * sc)
        + #lines * line_h + math.floor(24 * sc) + button_h + (stacked and (button_h + button_gap) or 0)
    local box_x = (W - box_w) / 2
    local box_y = math.max(math.floor(24 * sc), (H - box_h) / 2)
    -- A short window keeps the whole card on screen (a stacked action row makes it taller).
    if box_y + box_h > H then box_y = math.max(0, H - box_h) end
    state.playback_failure_rect = { x = box_x, y = box_y, w = box_w, h = box_h }

    -- Full-window scrim consumes the visual surface, while the nearly opaque
    -- card stays readable over bright HDR frames and above the seek timeline.
    draw_rect(ass, 0, 0, W, H, "000000", "55", 1.0)
    draw_rounded_rect(ass, box_x - 1, box_y - 1, box_x + box_w + 1, box_y + box_h + 1,
        math.floor(14 * sc), config.accent_color, "45", 1.0)
    draw_rounded_rect(ass, box_x, box_y, box_x + box_w, box_y + box_h,
        math.floor(13 * sc), "111111", "08", 1.0)

    local text_y = box_y + padding
    draw_text(ass, box_x + padding, text_y + math.floor(16 * sc),
        ass_escape_text(state.playback_failure_title), title_fs,
        config.text_color, "00", 1.0, 4, nil, true, bolder_weight.emphasis)
    text_y = text_y + math.floor(44 * sc)
    for _, line in ipairs(lines) do
        draw_text(ass, box_x + padding, text_y + line_h / 2,
            ass_escape_text(line), body_fs, config.dim_text_color, "00", 1.0, 4, nil, false, bolder_weight.secondary)
        text_y = text_y + line_h
    end

    local actions = {}
    local button_y = box_y + box_h - padding - button_h

    local function draw_action(name, label, x, y, w)
        local focused = state.playback_failure_focus == name
        draw_rounded_rect(ass, x, y, x + w, y + button_h,
            math.floor(8 * sc), focused and config.accent_color or "333333", focused and "10" or "20", 1.0)
        draw_text(ass, x + w / 2, y + button_h / 2,
            ass_escape_text(truncate_display_text(label, w - math.floor(8 * sc), body_fs)),
            body_fs, config.text_color, "00", 1.0, 5, nil, true, bolder_weight.label)
        table.insert(actions, { x = x, y = y, w = w, h = button_h, action = name })
    end
    local function label_of(name)
        if name == "switch_automatic" then return "Switch to Automatic" end
        if name == "retry" then return T("common.retry") end
        -- "Exit player" is native-only: the web's failure screen has no exit action.
        return "Exit player"
    end

    local row = names
    if stacked then
        local w = math.min(switch_w, box_w - padding * 2)
        draw_action("switch_automatic", label_of("switch_automatic"), box_x + box_w - padding - w,
            button_y - button_h - button_gap, w)
        row = {}
        for i = 2, #names do table.insert(row, names[i]) end
    end
    local button_x = box_x + box_w - padding - row_width(row)
    for _, name in ipairs(row) do
        draw_action(name, label_of(name), button_x, button_y, width_of(name))
        button_x = button_x + width_of(name) + button_gap
    end
    state.playback_failure_actions = actions

    if not state.playback_failure_overlay then
        state.playback_failure_overlay = mp.create_osd_overlay("ass-events")
    end
    state.playback_failure_overlay.data = ass.text
    state.playback_failure_overlay.res_x = W
    state.playback_failure_overlay.res_y = H
    state.playback_failure_overlay.z = 100
    state.playback_failure_overlay:update()
end

local function invoke_playback_failure_action(action)
    if not state.playback_failure_visible then return false end
    if action == "retry" and state.playback_failure_can_retry then
        mp.commandv("script-message", "silo-playback-retry")
    elseif action == "switch_automatic" and state.playback_failure_switch_automatic then
        mp.commandv("script-message", "silo-playback-switch-automatic")
    elseif action == "exit" then
        mp.commandv("script-message", "silo-exit")
    else
        return true
    end
    return true
end

local function move_playback_failure_focus(direction)
    if not state.playback_failure_visible then return false end
    local names = state.playback_failure_action_names()
    local at = 1
    for i, name in ipairs(names) do
        if name == state.playback_failure_focus then at = i end
    end
    local step = direction == "previous" and -1 or 1
    state.playback_failure_focus = names[((at - 1 + step) % #names) + 1]
    render_playback_failure()
    return true
end

--------------------------------------------------------------------------------
-- Skip Intro/Credits Button
--------------------------------------------------------------------------------

-- Upgraded rooms offer manual skips to permitted members. Keep the
-- viewer's saved solo mode intact when entering and leaving the room.
function state.ask_intro()
    return state.intro_mode == "ask" or (state.intro_mode == "always" and
        state.watch_party ~= nil and state.watch_party.party_upgrades == true)
end

local function update_skip_button_rect()
    if not state.skip_visible then
        state.skip_rect = nil
        return nil
    end

    update_osd_dimensions()
    local W = state.osd_width
    local H = state.osd_height
    local sc = ui_scale()
    -- IntroSkipButton.tsx: px-6, py-2, text-sm, right-6, bottom-24.
    local label_width = math.min(i18n.units(i18n.skip_text(state.skip_label)), 32) * 7.5
    local btn_w = math.floor(math.max(118, label_width + 48) * sc)
    local btn_h = math.floor(36 * sc)
    local btn_x = W - btn_w - math.floor(24 * sc)
    local btn_y = H - math.floor(96 * sc) - btn_h
    -- Every marker action sits on the Next Episode line: clear of the native
    -- seek bar's taller pointer target, whether or not the HUD is showing.
    compute_layout()
    if state.layout.seek_bar then
        btn_y = math.min(btn_y, state.layout.seek_bar.y - math.floor(12 * sc) - btn_h)
    end

    -- The open companion panel is a window above the picture and would cover the pill: it stands beside
    -- the panel, or over the top of it where the panel is a sheet (player-hud.css .hud-skip-pill).
    if state.companion and state.companion.open then
        local cs = tonumber(state.companion.scale) or 1
        local w, h = W / cs, H / cs
        if w > h and h <= 512 then
            btn_x = W - math.floor((math.min(384, w * 0.55) + 12) * cs) - btn_w
            if state.layout.floating_transport then
                for _, name in ipairs({'btn_play', 'btn_skip_back', 'btn_skip_fwd', 'btn_prev_ep', 'btn_next_ep'}) do
                    local r = state.layout[name]
                    if r and btn_x < r.x + r.w and r.x < btn_x + btn_w and btn_y < r.y + r.h and r.y < btn_y + btn_h then
                        btn_y = math.max(0, r.y - math.floor(8 * sc) - btn_h)
                    end
                end
            end
        elseif w < 640 then
            btn_y = math.min(btn_y, H - math.floor((math.min(470, h * 0.75) + 8) * cs) - btn_h)
        else
            btn_x = W - math.floor(396 * cs) - btn_w
        end
    end

    state.skip_rect = { x = btn_x, y = btn_y, w = btn_w, h = btn_h }
    return state.skip_rect
end

--------------------------------------------------------------------------------
-- Audio / Chapters Menus
--------------------------------------------------------------------------------

local function menu_window(count, offset, max_visible)
    if count <= 0 then return 1, 0 end
    max_visible = math.max(1, math.min(max_visible, count))
    offset = clamp(offset or 1, 1, math.max(1, count - max_visible + 1))
    return offset, math.min(count, offset + max_visible - 1)
end

local function render_audio_menu()
    if not state.audio_menu_visible then
        if state.audio_menu_overlay then
            state.audio_menu_overlay.data = ""
            state.audio_menu_overlay:update()
        end
        state.audio_menu_items = {}
        return
    end

    update_osd_dimensions()
    compute_layout()
    local ass = assdraw.ass_new()
    local W, H = state.osd_width, state.osd_height
    local sc = ui_scale()
    local padding = math.floor(12 * sc)
    local header_h = math.floor(30 * sc)
    local item_h = math.floor(56 * sc)
    local menu_w = math.min(math.floor(360 * sc), math.max(120, W - 20))
    local anchor = state.layout.btn_audio or state.layout.btn_more
    local menu_bottom = (state.layout.seek_bar and state.layout.seek_bar.y or
        anchor.y) - math.floor(8 * sc)
    local available_items_height = menu_bottom - math.floor(10 * sc)
        - header_h - padding * 2
    local max_visible = math.max(1, math.floor(available_items_height / item_h))
    max_visible = math.min(max_visible, 9)
    local first, last = menu_window(#state.audio_tracks, state.audio_menu_offset, max_visible)
    state.audio_menu_offset = first
    local visible_count = math.max(0, last - first + 1)
    local menu_h = padding * 2 + header_h + visible_count * item_h
    local menu_x = clamp(anchor.x + anchor.w - menu_w, 10, W - menu_w - 10)
    local menu_y = math.max(10, menu_bottom - menu_h)

    draw_rounded_rect(ass, menu_x, menu_y, menu_x + menu_w, menu_y + menu_h,
        math.floor(8 * sc), "101010", "1A", 1.0)
    draw_text(ass, menu_x + padding, menu_y + padding + header_h / 2, ass_escape_text(i18n.upper("web.player.audioMenu.heading")),
        math.floor(12 * sc), config.text_color, "70", 1.0, 4, nil, true, bolder_weight.emphasis)

    local cy = menu_y + padding + header_h
    state.audio_menu_items = {}
    local keyboard_row = 0
    for i = first, last do
        keyboard_row = keyboard_row + 1
        local track = state.audio_tracks[i]
        local index = tonumber(track.index) or (i - 1)
        local active = index == state.active_audio
        if state.keyboard_menu_kind == "audio"
            and state.keyboard_menu_index == keyboard_row then
            draw_rounded_rect(ass, menu_x + math.floor(4 * sc), cy + math.floor(2 * sc),
                menu_x + menu_w - math.floor(4 * sc), cy + item_h - math.floor(2 * sc),
                math.floor(5 * sc), config.text_color, "E8", 1.0)
        end
        if active then
            draw_rect(ass, menu_x, cy, menu_x + menu_w, cy + item_h,
                config.text_color, "F2", 1.0)
            draw_text(ass, menu_x + padding, cy + item_h / 2, "\226\156\147",
                math.floor(14 * sc), config.text_color, "00", 1.0, 4)
        end

        local text_x = menu_x + padding + math.floor(22 * sc)
        local title = track.menu_stream_title or track.title or track.embedded_title
        local channels = tonumber(track.channels) or 0
        local channel_label = ""
        if channels == 8 then channel_label = "7.1"
        elseif channels == 6 then channel_label = "5.1"
        elseif channels == 2 then channel_label = i18n.upper("web.common.format.channels.stereo")
        elseif channels > 0 then channel_label = i18n.upper("web.common.format.channels.count", channels) end

        local codec_label = tostring(track.codec or "")
        local codec_lower = codec_label:lower()
        if codec_lower:find("atmos", 1, true) then codec_label = "ATMOS"
        elseif codec_lower:find("truehd", 1, true) then codec_label = "TRUEHD"
        elseif codec_lower:find("dts%-hd") or codec_lower:find("dts:x", 1, true) then codec_label = "DTS-HD"
        elseif codec_lower:find("dts", 1, true) then codec_label = "DTS"
        elseif codec_lower:find("eac3", 1, true) or codec_lower:find("e%-ac%-3") then codec_label = "EAC3"
        else codec_label = codec_label:upper() end

        if not title or title == "" then
            title = track.language and track.language ~= "" and lang_name(track.language)
                or TF("web.player.audioMenu.trackFallback", { number = tostring(index + 1) })
        end
        draw_text(ass, text_x, cy + math.floor(18 * sc),
            ass_escape_text(title), math.floor(14 * sc), config.text_color,
            active and "00" or "24", 1.0, 4, nil, true, active and bolder_weight.label)

        -- Match the WebUI's compact codec/channel/default pills. Anchoring
        -- them to the right keeps technical identity visible for long titles.
        local badges = {}
        if codec_label ~= "" then table.insert(badges, codec_label) end
        if channel_label ~= "" then table.insert(badges, channel_label) end
        local default_badge = track.default and i18n.upper("web.player.audioMenu.defaultBadge") or nil
        if default_badge then table.insert(badges, default_badge) end
        local badge_right = menu_x + menu_w - padding
        for badge_index = #badges, 1, -1 do
            local badge = badges[badge_index]
            local badge_w = math.floor((i18n.units(badge) * 5.6 + 13) * sc)
            local badge_h = math.floor(16 * sc)
            local badge_x = badge_right - badge_w
            local badge_y = cy + math.floor(9 * sc)
            draw_rounded_rect(ass, badge_x, badge_y, badge_right, badge_y + badge_h,
                math.floor(3 * sc), config.text_color,
                (default_badge and badge_index == #badges) and "C8" or "DC", 1.0)
            draw_text(ass, badge_x + badge_w / 2, badge_y + badge_h / 2,
                ass_escape_text(badge), math.floor(9.5 * sc), config.text_color, "48", 1.0, 5, nil, true, bolder_weight.label)
            badge_right = badge_x - math.floor(6 * sc)
        end

        local meta = {}
        local language = track.language and lang_name(track.language) or ""
        if language ~= "" and language:lower() ~= tostring(title):lower() then
            table.insert(meta, language)
        end
        if track.layout and track.layout ~= "" then table.insert(meta, track.layout) end
        local bitrate = tonumber(track.bitrate) or 0
        if bitrate > 0 then table.insert(meta, string.format("%d kbps", math.floor(bitrate + 0.5))) end
        local sample_rate = tonumber(track.sample_rate) or 0
        if sample_rate > 0 then
            -- WebUI mediaFormat.ts presents the source value in hertz.
            table.insert(meta, string.format("%d Hz", math.floor(sample_rate + 0.5)))
        end
        local bit_depth = tonumber(track.bit_depth) or 0
        if bit_depth > 0 then table.insert(meta, tostring(bit_depth) .. "-bit") end
        draw_text(ass, text_x, cy + math.floor(40 * sc),
            ass_escape_text(table.concat(meta, " · ")), math.floor(11 * sc), config.text_color, "72", 1.0, 4, nil, false, bolder_weight.secondary)

        table.insert(state.audio_menu_items,
            { x = menu_x, y = cy, w = menu_w, h = item_h, index = index })
        cy = cy + item_h
    end

    if not state.audio_menu_overlay then
        state.audio_menu_overlay = mp.create_osd_overlay("ass-events")
    end
    state.audio_menu_overlay.data = ass.text
    state.audio_menu_overlay.res_x = W
    state.audio_menu_overlay.res_y = H
    state.audio_menu_overlay.z = 70
    state.audio_menu_overlay:update()
end

local function render_chapter_menu()
    if not state.chapter_menu_visible then
        remove_chapter_thumbnail_menu_overlays()
        if state.chapter_menu_overlay then
            state.chapter_menu_overlay.data = ""
            state.chapter_menu_overlay:update()
        end
        state.chapter_menu_items = {}
        return
    end

    update_osd_dimensions()
    compute_layout()
    local ass = assdraw.ass_new()
    local W, H = state.osd_width, state.osd_height
    local sc = ui_scale()
    local padding = math.floor(12 * sc)
    local header_h = math.floor(30 * sc)
    local item_h = math.floor(64 * sc)
    local menu_w = math.min(math.floor(300 * sc), math.max(120, W - 20))
    local anchor = state.layout.btn_chapters or state.layout.btn_more
    local menu_bottom = (state.layout.seek_bar and state.layout.seek_bar.y or
        anchor.y) - math.floor(8 * sc)
    local available_items_height = menu_bottom - math.floor(10 * sc)
        - header_h - padding * 2
    local max_visible = math.max(1, math.floor(available_items_height / item_h))
    max_visible = math.min(max_visible, 12)
    local first, last = menu_window(#state.chapters, state.chapter_menu_offset, max_visible)
    state.chapter_menu_offset = first
    local visible_count = math.max(0, last - first + 1)
    local menu_h = padding * 2 + header_h + visible_count * item_h
    local menu_x = clamp(anchor.x + anchor.w - menu_w, 10, W - menu_w - 10)
    local menu_y = math.max(10, menu_bottom - menu_h)

    draw_rounded_rect(ass, menu_x, menu_y, menu_x + menu_w, menu_y + menu_h,
        math.floor(8 * sc), "101010", "1A", 1.0)
    draw_text(ass, menu_x + padding, menu_y + padding + header_h / 2, ass_escape_text(i18n.upper("web.player.chaptersMenu.heading")),
        math.floor(12 * sc), config.text_color, "70", 1.0, 4, nil, true, bolder_weight.emphasis)

    local cy = menu_y + padding + header_h
    state.chapter_menu_items = {}
    local keyboard_row = 0
    for i = first, last do
        keyboard_row = keyboard_row + 1
        local chapter = state.chapters[i]
        local start_seconds = tonumber(chapter.start_seconds) or 0
        local end_seconds = tonumber(chapter.end_seconds) or math.huge
        local active = state.time_pos >= start_seconds and state.time_pos < end_seconds
        if state.keyboard_menu_kind == "chapters"
            and state.keyboard_menu_index == keyboard_row then
            draw_rounded_rect(ass, menu_x + math.floor(4 * sc), cy + math.floor(2 * sc),
                menu_x + menu_w - math.floor(4 * sc), cy + item_h - math.floor(2 * sc),
                math.floor(5 * sc), config.text_color, "E8", 1.0)
        end
        if active then
            draw_rect(ass, menu_x, cy, menu_x + menu_w, cy + item_h,
                config.text_color, "F2", 1.0)
        end

        local thumb_x = menu_x + padding
        local thumb_y = cy + math.floor(8 * sc)
        local thumb_w = math.floor(80 * sc)
        local thumb_h = math.floor(48 * sc)
        local overlay_id = chapter_thumbnail_menu_overlay_first + (i - first)
        request_chapter_thumbnail(chapter)
        if not update_chapter_thumbnail_overlay(
            chapter, thumb_x, thumb_y, thumb_w, thumb_h, overlay_id) then
            draw_rounded_rect(ass, thumb_x, thumb_y, thumb_x + thumb_w, thumb_y + thumb_h,
                math.floor(4 * sc), "242424", "08", 1.0)
            draw_text(ass, thumb_x + thumb_w / 2, thumb_y + thumb_h / 2,
                "CH", math.floor(9 * sc), config.text_color, "D0", 1.0, 5, nil, true, bolder_weight.label)
        end

        local text_x = thumb_x + thumb_w + math.floor(12 * sc)
        draw_text(ass, text_x, cy + math.floor(25 * sc),
            ass_escape_text(chapter.title or TF("web.audiobooks.chapter.fallbackTitle", { number = tostring(i) })), math.floor(14 * sc),
            config.text_color, active and "00" or "28", 1.0, 4, nil, active, active and bolder_weight.label)
        draw_text(ass, text_x, cy + math.floor(44 * sc),
            format_time(start_seconds), math.floor(11 * sc), config.text_color, "78", 1.0, 4, "Consolas", false, bolder_weight.label)
        table.insert(state.chapter_menu_items,
            { x = menu_x, y = cy, w = menu_w, h = item_h, start_seconds = start_seconds })
        cy = cy + item_h
    end

    local visible_overlays = math.max(0, last - first + 1)
    for overlay_id = chapter_thumbnail_menu_overlay_first + visible_overlays,
        chapter_thumbnail_menu_overlay_last do
        remove_chapter_thumbnail_overlay(overlay_id)
    end

    if not state.chapter_menu_overlay then
        state.chapter_menu_overlay = mp.create_osd_overlay("ass-events")
    end
    state.chapter_menu_overlay.data = ass.text
    state.chapter_menu_overlay.res_x = W
    state.chapter_menu_overlay.res_y = H
    state.chapter_menu_overlay.z = 70
    state.chapter_menu_overlay:update()
end

local function update_next_episode_button_rect()
    if not state.next_ep_visible then
        state.next_ep_rect = nil
        return nil
    end

    compute_layout()
    local W = state.osd_width
    local sc = ui_scale()
    local btn_w = math.floor(180 * sc)
    local btn_h = math.floor(44 * sc)
    local btn_x = W - btn_w - 40
    -- Clear the whole seek pointer target, not just the thin visible rail.
    local btn_y = state.layout.seek_bar.y - math.floor(12 * sc) - btn_h

    state.next_ep_rect = { x = btn_x, y = btn_y, w = btn_w, h = btn_h }
    return state.next_ep_rect
end

local function point_on_skip_button(mx, my)
    local r = update_skip_button_rect()
    return r ~= nil and point_in_rect(mx, my, r)
end

local function point_on_next_episode_button(mx, my)
    local r = update_next_episode_button_rect()
    return r ~= nil and point_in_rect(mx, my, r)
end

local function point_on_next_episode_countdown_action(mx, my)
    for _, item in ipairs(state.next_ep_countdown_actions or {}) do
        if point_in_rect(mx, my, item) then return item.action end
    end
    return nil
end

local function point_on_floating_action_button(mx, my)
    for _, item in ipairs(state.buffering_quality_actions or {}) do
        if point_in_rect(mx, my, item) then return true end
    end
    return point_on_skip_button(mx, my) or point_on_next_episode_button(mx, my) or state.point_on_companion_chip(mx, my)
end

render_skip_button = function()
    if state.osc_disabled or not state.skip_visible then
        state.skip_hovered = false
        if state.skip_overlay then
            state.skip_overlay.data = ""
            state.skip_overlay:update()
        end
        state.skip_rect = nil
        return
    end

    local r = update_skip_button_rect()
    if not r then return end

    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height

    local sc = ui_scale()
    local fs = math.floor(14 * sc)
    local radius = math.max(1, math.floor(4 * sc))

    -- WebUI: border-white/40 over bg-black/70; hover switches to white/20.
    -- ASS alpha is inverse opacity (00 opaque, FF transparent).
    draw_rounded_rect(ass, r.x, r.y, r.x + r.w, r.y + r.h,
        radius, "FFFFFF", "99", 1.0)
    draw_rounded_rect(ass, r.x + 1, r.y + 1, r.x + r.w - 1, r.y + r.h - 1,
        math.max(1, radius - 1), state.skip_hovered and "FFFFFF" or "000000",
        state.skip_hovered and "CC" or "4D", 1.0)

    local fill = math.floor((r.w - 2) * (state.skip_progress or 0))
    if fill > 0 then
        draw_rounded_rect(ass, r.x + 1, r.y + 1, r.x + r.w - 1, r.y + r.h - 1,
            math.max(1, radius - 1), "FFFFFF", "CC", 1.0, r.x + 1 + fill)
    end
    state.skip_fill_pixels = fill

    -- Text
    draw_text(ass, r.x + r.w / 2, r.y + r.h / 2,
        ass_escape_text(truncate_display_text(i18n.skip_text(state.skip_label), r.w - math.floor(16 * sc), fs)),
        fs, config.text_color, "00", 1.0, 5, nil, true, bolder_weight.label)

    local details_y = r.y - 8 * sc
    if state.skip_label == "Watch Intro" then
        -- Reserve a line above the button for the confirmation. Its width is
        -- independent of the action and its space stays clear of provenance.
        local caption = T("introSkip.pill.undoCaption")
        local caption_fs = math.floor(12 * sc)
        local padding = math.floor(12 * sc)
        local bottom = r.y - math.floor(6 * sc)
        local top = bottom - math.floor(24 * sc)
        local right = r.x + r.w
        local width = math.min(right, math.ceil(i18n.units(caption) * caption_fs * 0.58) + 2 * padding)
        if top >= 0 and width > 2 * padding then
            local caption_radius = math.floor((bottom - top) / 2)
            draw_rounded_rect(ass, right - width, top, right, bottom, caption_radius, "FFFFFF", "E0", 1.0)
            draw_rounded_rect(ass, right - width + 1, top + 1, right - 1, bottom - 1,
                caption_radius - 1, "101013", "12", 1.0)
            draw_text(ass, right - width / 2, (top + bottom) / 2,
                ass_escape_text(truncate_display_text(caption, width - 2 * padding, caption_fs)),
                caption_fs, config.text_color, "20", 1.0, 5)
            details_y = top - 8 * sc
        end
    end

    local kind = state.skip_offer and state.skip_offer.kind or "intro"
    local details = state.marker_details and state.marker_details[kind]
    if type(details) == "string" and details ~= "" then
        draw_text(ass, r.x + r.w, details_y, ass_escape_text(truncate_chars(details, 90)),
            math.floor(12 * sc), config.text_color, "40", 1.0, 3, nil, true)
    end

    if not state.skip_overlay then
        state.skip_overlay = mp.create_osd_overlay("ass-events")
    end
    state.skip_overlay.data = ass.text
    state.skip_overlay.res_x = W
    state.skip_overlay.res_y = H
    state.skip_overlay.z = 55
    state.skip_overlay:update()
end

-- The viewer asked to hear a line: an earlier one Ask started this file for, or the one it replays
-- until their next seek. An intro or recap that holds it is not skipped on its own, once.
function state.holds_asked_line(first, last)
    local hold = state.marker_hold
    if not hold or not hold.file or hold.file ~= state.marker_file_id then return false end
    return (hold.jump ~= nil and hold.jump >= first and hold.jump < last)
        or (hold.replay ~= nil and hold.replay >= first and hold.replay < last)
end

-- The deadline is also the fill clock. A brief rebuffer keeps its original
-- deadline. A sustained pause restores what was left at the pause edge.
function state.update_skip_clock(prompt, now, playing, covered)
    if covered or not playing then
        if prompt.deadline then
            prompt.paused_at = prompt.paused_at or now
            if covered or now - prompt.paused_at >= state.marker_prompts.pause_grace then
                prompt.remaining = math.max(0, prompt.deadline - prompt.paused_at)
                prompt.deadline, prompt.paused_at = nil, nil
            end
        end
        -- While the pause is settling the fill may run, but expiry waits.
        return prompt.deadline and math.max(0, prompt.deadline - now) or prompt.remaining
    end
    if prompt.paused_at and now - prompt.paused_at >= state.marker_prompts.pause_grace then
        prompt.remaining = math.max(0, prompt.deadline - prompt.paused_at)
        prompt.deadline = nil
    end
    prompt.paused_at = nil
    if prompt.remaining > 0 then
        prompt.deadline = prompt.deadline or now + prompt.remaining
        if now >= prompt.deadline then prompt.remaining, prompt.deadline = 0, nil end
    end
    return prompt.deadline and prompt.deadline - now or prompt.remaining
end

function state.show_skip_offer(prompt, remaining)
    local previous, was_timed = state.skip_offer, state.skip_timed
    state.skip_offer = prompt
    state.skip_visible = prompt ~= nil
    state.skip_timed = prompt ~= nil and prompt.remaining > 0
    state.skip_progress = state.skip_timed and (1 - remaining / state.marker_prompts.duration) or nil
    if prompt then state.skip_label, state.skip_target = prompt.label, prompt.target end
    local r = state.skip_rect
    if previous ~= prompt or was_timed ~= state.skip_timed
        or (prompt and (not r or math.floor((r.w - 2) * (state.skip_progress or 0)) ~= state.skip_fill_pixels)) then
        render_skip_button()
    end
end

function state.pause_skip_offers(now)
    local prompts = state.marker_prompts
    for _, prompt in pairs(prompts.offers) do state.update_skip_clock(prompt, now, false, true) end
    if prompts.undo then state.update_skip_clock(prompts.undo, now, false, true) end
    state.show_skip_offer(nil)
end

function state.automatic_intro_pending()
    local pending = state.marker_prompts.pending
    return pending and pending.automatic and pending.prompt.kind == "intro"
end

function state.request_marker_skip(prompt, automatic)
    local prompts = state.marker_prompts
    local pending = prompts.pending
    if prompt.kind ~= "intro" and state.automatic_intro_pending() then return end
    if pending and pending.prompt == prompt and not pending.retry then return end
    local at = mp.get_time()
    local target = state.duration > 0 and math.min(state.duration, prompt.target) or prompt.target
    prompts.pending = { prompt = prompt, target = target, automatic = automatic, at = at, origin = state.time_pos,
        last_position = state.time_pos, last_at = at }
    local intent = prompt.label == "Skip Intro" and "skip_intro" or prompt.kind == "recap" and "skip_recap" or nil
    seek_and_resume(prompt.target, "absolute+keyframes", automatic, intent)
end

function state.settle_marker_skip(pos, now)
    local prompts = state.marker_prompts
    local pending = prompts.pending
    if not pending or state.transport_reloading or prompts.awaiting_position then return end
    local prompt = pending.prompt
    local speed = mp.get_property_number("speed", 1)
    -- Only the host's tracked seek can identify an early keyframe. Otherwise
    -- require fresh movement near the target, not playback after a prior seek.
    local jumped = math.abs(pos - pending.last_position) > (now - pending.last_at) * speed + 0.25
    local landed = jumped or (pending.seek and pos ~= pending.last_position)
    local moved = (pos - pending.origin) * (pending.target > pending.origin and 1 or -1)
    if pending.tracked_landing or (landed and moved > 0
        and math.abs(pos - pending.target) < math.min(3, math.abs(pending.target - pending.origin) / 2)) then
        prompts.resolved[prompt.key] = true
        if prompt == prompts.undo then
            prompts.undo = nil
        elseif pending.automatic and prompt.kind == "intro" then
            prompts.undo = { kind = "intro", key = prompt.key, label = "Watch Intro",
                target = prompt.first, remaining = state.marker_prompts.duration }
        end
        prompts.pending = nil
    elseif now - pending.at >= 5 or (jumped and prompt.first
        and (pos > pending.target + 3 or (not pending.automatic and pos < prompt.first))) then
        prompts.pending = nil
    else
        -- The triggering scrub may land before the marker starts. Consume its
        -- movement, but keep waiting for the queued skip. If playback simply
        -- continued after a seek event, allow a manual retry in the meantime.
        if landed then
            pending.seek = nil
            pending.retry = not jumped
        end
        pending.last_position, pending.last_at = pos, now
    end
end

function state.valid_marker_range(first, last)
    return first and last and first >= 0 and last > first and last < math.huge
end

function state.in_preview(pos)
    return state.valid_marker_range(state.preview_start, state.preview_end)
        and pos >= state.preview_start and pos < state.preview_end
end

function state.marker_key(kind, first, last)
    return table.concat({state.marker_content_id or "", state.marker_file_id or "", kind, first, last}, ":")
end

function state.marker_offer(kind, first, last, label)
    local prompts = state.marker_prompts
    local prompt = prompts.offers[kind]
    if prompt and prompt.first == first and prompt.target == last then return prompt end
    local key = state.marker_key(kind, first, last)
    return { kind = kind, key = key, first = first, target = last, label = label, remaining = state.marker_prompts.duration }
end

function state.visible_marker_offer(prompt, now, playing, covered)
    if not prompt or state.marker_prompts.resolved[prompt.key] then return nil end
    local remaining = state.update_skip_clock(prompt, now, playing, covered)
    if not state.visible then prompt.dismissed = nil end
    if covered then return nil end
    if prompt.remaining > 0 then return prompt, remaining end
    if state.visible and not prompt.dismissed then return prompt end
end

check_skip_markers = function()
    local pos, now = state.time_pos, mp.get_time()
    if pos < 0 then return end
    -- The new offset can be published while time-pos still belongs to the
    -- outgoing file. Don't project ranges or settle seeks on that timeline.
    local prompts = state.marker_prompts
    if state.transport_reloading or prompts.awaiting_position then return end
    state.settle_marker_skip(pos, now)

    -- Project only the active structured ranges. Kinds absent from this
    -- payload still use the host's singular watch-range fallback.
    if type(state.marker_segments) == "table" then
        for _, kind in ipairs({"intro", "recap", "credits", "preview"}) do
            local first, last
            for _, segment in ipairs(state.marker_segments) do
                if segment.kind == kind then
                    local a, b = tonumber(segment.start_seconds), tonumber(segment.end_seconds)
                    if state.valid_marker_range(a, b) then
                        first, last = 0, 0
                        if pos >= a and pos < b then first, last = a, b; break end
                    end
                end
            end
            if first then state[kind .. "_start"], state[kind .. "_end"] = first, last end
        end
    end

    -- The compact Next Episode fallback shares the credits and preview slot.
    check_next_episode_button()
    if state.party_countdown or state.watch_party and state.watch_party.can_seek == false then
        state.pause_skip_offers(now)
        return
    end

    local intro, recap, credits, preview
    if not state.intro_mode_pending and state.intro_mode ~= "never" and pos >= state.intro_start and pos < state.intro_end then
        intro = state.marker_offer("intro", state.intro_start, state.intro_end, "Skip Intro")
    end
    if pos >= state.recap_start and pos < state.recap_end then
        recap = state.marker_offer("recap", state.recap_start, state.recap_end, "Skip Recap")
    end
    if credits_marker_is_plausible() and pos >= state.credits_start and pos < state.credits_end then
        credits = state.marker_offer("credits", state.credits_start, state.credits_end, "Skip Credits")
    end
    if state.in_preview(pos) then
        preview = state.marker_offer("preview", state.preview_start, state.preview_end, "Skip Preview")
    end
    if not state.intro_mode_pending then prompts.offers.intro = intro end
    prompts.offers.recap, prompts.offers.credits, prompts.offers.preview = recap, credits, preview

    local blocked = state.osc_disabled or state.post_roll_active or state.playback_loading
        or state.playback_failure_visible or state.next_ep_countdown_active
    local covered = blocked or state.next_ep_visible
    local playing = not mp.get_property_native("pause") and not mp.get_property_native("paused-for-cache")
    local can_manage_timeline = state.watch_party == nil or
        (state.watch_party.is_host == true and state.watch_party.party_upgrades ~= true)
    if not blocked and can_manage_timeline and not prompts.pending then
        local automatic
        if not state.ask_intro() and intro and not prompts.attempted[intro.key] and not prompts.resolved[intro.key] then
            automatic = intro
        elseif not state.watch_party and state.auto_skip_recap and recap
            and not prompts.attempted[recap.key] and not prompts.resolved[recap.key] then
            automatic = recap
        elseif state.auto_skip_credits and credits and not prompts.attempted[credits.key] and not prompts.resolved[credits.key] then
            automatic = credits
        end
        if automatic then
            prompts.attempted[automatic.key] = true
            if automatic.kind == "credits" or not state.holds_asked_line(automatic.first, automatic.target) then
                state.request_marker_skip(automatic, true)
            end
        end
    end

    local auto_pending = prompts.pending and prompts.pending.automatic and not prompts.pending.retry and prompts.pending.prompt
    local shown, remaining
    if prompts.undo and not state.intro_mode_pending then
        remaining = state.update_skip_clock(prompts.undo, now, playing, covered)
        if prompts.undo.remaining == 0 then prompts.undo = nil end
        if not covered then shown = prompts.undo end
    end
    local intro_offer, intro_remaining = state.visible_marker_offer(intro, now, playing, covered or shown or intro == auto_pending)
    if not shown then shown, remaining = intro_offer, intro_remaining end
    local lower_covered = covered or shown or state.automatic_intro_pending()
    local recap_offer, recap_remaining = state.visible_marker_offer(recap, now, playing, lower_covered or recap == auto_pending)
    local credits_offer, credits_remaining = state.visible_marker_offer(credits, now, playing, lower_covered or recap or credits == auto_pending)
    local preview_offer, preview_remaining = state.visible_marker_offer(preview, now, playing, lower_covered or recap or credits)
    if not shown then shown, remaining = recap_offer or credits_offer or preview_offer, recap_remaining or credits_remaining or preview_remaining end
    state.show_skip_offer(shown, remaining)
end

-- Decide whether the Next Episode button should be visible right now.
-- Called every tick. Rules:
--   1. Host has flagged next_ep_available (AutoDetectNextEpisode ran)
--   2. Current position is in the final 5% and outside credits and previews.
check_next_episode_button = function()
    local was_visible = state.next_ep_visible
    state.next_ep_visible = false

    if not state.next_ep_available or state.next_up_hidden then
        if state.next_ep_visible ~= was_visible then render_next_episode_button() end
        return
    end

    local pos = state.time_pos
    local dur = state.duration
    if pos <= 0 or dur <= 0 then
        if state.next_ep_visible ~= was_visible then render_next_episode_button() end
        return
    end

    local in_credits = credits_marker_is_plausible()
                   and pos >= state.credits_start
                   and pos < state.credits_end
    local near_end = pos >= dur * 0.95

    -- Credits belong to Skip Credits (the 10-second Up next card at the credits
    -- marker is gone, silo-server #4502). Keep this compact button only as a
    -- final-five-percent fallback outside both skippable end regions.
    if near_end and not in_credits and not state.in_preview(pos) then
        state.next_ep_visible = true
    end

    if state.next_ep_visible ~= was_visible then
        render_next_episode_button()
    end
end

-- Host-owned navigation for the Next Episode button. Next Up itself is the
-- host's post-roll screen, opened Show Next Up (playback.next_up_prompt_seconds)
-- before the end of the file; the script no longer times anything from the
-- credits marker.
local function request_next_episode(trigger)
    local content = tostring(state.marker_content_id or "")
    if content ~= "" then
        mp.commandv("script-message", "silo-next-episode", trigger, content,
            tostring(state.marker_load_generation or 0), tostring(state.marker_play_generation or 0))
    else
        mp.commandv("script-message", "silo-next-episode", trigger)
    end
end

local function remove_next_episode_still()
    if state.next_ep_still_shown then pcall(mp.command_native, {name="overlay-remove", id=31}) end
    state.next_ep_still_shown = nil
    state.next_ep_still_rect = nil
end

render_next_episode_countdown = function()
    if state.osc_disabled or not state.next_ep_countdown_active or not state.next_ep_detail then
        if state.next_ep_countdown_overlay then
            state.next_ep_countdown_overlay.data = ""
            state.next_ep_countdown_overlay:update()
        end
        state.next_ep_countdown_actions = {}
        remove_next_episode_still()
        return
    end

    compute_layout()
    local W = state.osd_width
    local H = state.osd_height
    local sc = ui_scale()
    -- #3993 NextEpisodeOverlay: a 24rem HUD card; "Up next in N" with the
    -- count in the accent, the episode code, the title, then Play Next Up and
    -- Cancel, and the countdown as an accent fill along the bottom edge.
    local card_w = math.floor(math.min(384 * sc, W - 32 * sc))
    local pad = math.floor(16 * sc)
    local gap = math.floor(8 * sc)
    local button_h = math.floor(36 * sc)
    local bar_h = math.max(2, math.floor(4 * sc))
    local text_h = math.floor(62 * sc)
    local card_h = pad + text_h + math.floor(12 * sc) + button_h + pad + bar_h
    local card_x = W - math.floor(32 * sc) - card_w
    if card_x < math.floor(16 * sc) then card_x = math.floor(16 * sc) end
    -- Same anchor as the Next Episode pill: clear the whole seek pointer target.
    local card_y = state.layout.seek_bar.y - math.floor(12 * sc) - card_h
    local cancel_w = math.floor(84 * sc)
    local play_x = card_x + pad
    local buttons_y = card_y + pad + text_h + math.floor(12 * sc)
    local cancel_x = card_x + card_w - pad - cancel_w
    local play_w = cancel_x - gap - play_x

    local ass = assdraw.ass_new()
    -- --hud-panel: rgb(16 16 19 / 0.93) with a hairline.
    draw_rounded_rect(ass, card_x - 1, card_y - 1, card_x + card_w + 1, card_y + card_h + 1,
        math.floor(12 * sc) + 1, "FFFFFF", "E0", 1.0)
    draw_rounded_rect(ass, card_x, card_y, card_x + card_w, card_y + card_h,
        math.floor(12 * sc), "131010", "12", 1.0)

    local detail = state.next_ep_detail
    local text_x = card_x + pad
    local text_w = card_w - 2 * pad
    if detail.still_url and detail.still_key then
        local image_w, image_h = math.floor(112 * sc), math.floor(63 * sc)
        local image_x, image_y = card_x + pad, card_y + pad
        text_x, text_w = image_x + image_w + pad, text_w - image_w - pad
        draw_rounded_rect(ass, image_x, image_y, image_x + image_w, image_y + image_h, 8 * sc, "FFFFFF", "EF", 1.0)
        if state.next_ep_still_requested ~= detail.still_key then
            state.next_ep_still_requested = detail.still_key
            mp.commandv("script-message", "silo-next-episode-still-request", detail.still_key)
        end
        local image = state.next_ep_still
        if image and image.key == detail.still_key then
            local signature = table.concat({image.file,image_x,image_y,image_w,image_h},"|")
            if signature ~= state.next_ep_still_shown then
                pcall(mp.command_native,{name="overlay-add",id=31,x=image_x,y=image_y,file=image.file,offset=0,fmt="bgra",w=image.w,h=image.h,stride=image.stride,dw=image_w,dh=image_h})
                state.next_ep_still_shown = signature
            end
            state.next_ep_still_rect = {x=image_x,y=image_y,w=image_w,h=image_h}
        end
    else remove_next_episode_still() end
    -- Off/unresolved autoplay leaves the same manual card without a timer.
    local remaining = tostring(state.next_ep_countdown_remaining)
    local label_size = math.floor(12 * sc)
    local lead_text = truncate_display_text(state.auto_play_next == true
        and TN("web.player.nextEpisode.upNextIn", state.next_ep_countdown_remaining)
        or T("web.player.upNext.heading"), text_w, label_size)
    local count_at, count_end
    if state.auto_play_next == true then count_at, count_end = lead_text:find(remaining, 1, true) end
    local lead = count_at and (ass_escape_text(lead_text:sub(1, count_at - 1)) .. "{" .. ass_color(config.accent_color) .. "}" ..
        remaining .. "{" .. ass_color("B3BABD") .. "}" .. ass_escape_text(lead_text:sub(count_end + 1)))
        or ass_escape_text(lead_text)
    draw_text(ass, text_x, card_y + pad + math.floor(8 * sc), lead,
        label_size, "B3BABD", "00", 1.0, 4, nil, true, bolder_weight.label)

    draw_text(ass, text_x, card_y + pad + math.floor(26 * sc),
        ass_escape_text(truncate_display_text(TF("web.player.nextEpisode.seasonEpisode", {
            season = tostring(detail.season_number or "?"), episode = tostring(detail.episode_number or "?") }),
            text_w, math.floor(12 * sc))),
        math.floor(12 * sc), "B3BABD", "00", 1.0, 4, nil, false, bolder_weight.secondary)
    local title = truncate_display_text(tostring(detail.title or ""), text_w, math.floor(16 * sc))
    if title ~= "" then
        draw_text(ass, text_x, card_y + pad + math.floor(48 * sc), ass_escape_text(title),
            math.floor(16 * sc), "EFF3F5", "00", 1.0, 4, nil, true, bolder_weight.emphasis)
    end

    draw_rounded_rect(ass, play_x, buttons_y, play_x + play_w, buttons_y + button_h,
        button_h / 2, "EFF3F5", "00", 1.0)
    draw_play_icon(ass, play_x + play_w / 2 - math.floor(36 * sc), buttons_y + button_h / 2,
        math.floor(14 * sc), "110E0E", "00", 1.0)
    draw_text(ass, play_x + play_w / 2 + math.floor(8 * sc), buttons_y + button_h / 2,
        ass_escape_text(truncate_display_text(T("web.player.nextEpisode.playNow"), play_w - math.floor(56 * sc), math.floor(13 * sc))),
        math.floor(13 * sc), "110E0E", "00", 1.0, 5, nil, true, bolder_weight.emphasis)

    draw_rounded_rect(ass, cancel_x, buttons_y, cancel_x + cancel_w, buttons_y + button_h,
        button_h / 2, "FFFFFF", "E6", 1.0)
    draw_text(ass, cancel_x + cancel_w / 2, buttons_y + button_h / 2,
        ass_escape_text(truncate_display_text(T("common.cancel"), cancel_w - math.floor(8 * sc), math.floor(13 * sc))),
        math.floor(13 * sc), "EFF3F5", "00", 1.0, 5, nil, true, bolder_weight.label)

    local bar_y = card_y + card_h - bar_h
    local elapsed = clamp(1 - (tonumber(state.next_ep_countdown_remaining) or 10) / 10, 0, 1)
    if state.auto_play_next == true then
        draw_rect(ass, card_x, bar_y, card_x + card_w, card_y + card_h, "FFFFFF", "E6", 1.0)
        if elapsed > 0 then
            draw_rect(ass, card_x, bar_y, card_x + card_w * elapsed, card_y + card_h, config.accent_color, "00", 1.0)
        end
    end

    state.next_ep_countdown_actions = {
        { action = "play", x = play_x, y = buttons_y, w = play_w, h = button_h },
        { action = "cancel", x = cancel_x, y = buttons_y, w = cancel_w, h = button_h },
    }

    if not state.next_ep_countdown_overlay then
        state.next_ep_countdown_overlay = mp.create_osd_overlay("ass-events")
    end
    state.next_ep_countdown_overlay.data = ass.text
    state.next_ep_countdown_overlay.res_x = W
    state.next_ep_countdown_overlay.res_y = H
    state.next_ep_countdown_overlay.z = 57
    state.next_ep_countdown_overlay:update()
end

-- Native equivalent of PlayerLoadingCover.tsx and the floating rebuffer
-- spinner (#3993). The plan read and first frame show the title's backdrop,
-- dimmed under the spinner; rebuffering leaves the picture visible and puts
-- the ring on a dark disc. The host composes the backdrop as an owned BGRA
-- bitmap (dimmed, with a clear disc at the centre); libmpv draws such bitmaps
-- above ASS, so the spinner sits on its own black disc inside that clearing.
local loading_cover_overlay_id = 30
-- Matches LoadingCoverBitmap.FeatherRadius: the disc fills the clearing.
local loading_cover_disc_radius = 44

local function remove_loading_cover()
    if not state.loading_backdrop_shown then return end
    pcall(mp.command_native, { name = "overlay-remove", id = loading_cover_overlay_id })
    state.loading_backdrop_shown = nil
end

local function update_loading_cover(W, H)
    local backdrop = state.loading_backdrop
    if not backdrop or not state.playback_loading or state.osc_disabled then
        remove_loading_cover()
        return false
    end
    local signature = table.concat({ backdrop.file, tostring(backdrop.frame or 0), tostring(W), tostring(H) }, "|")
    if state.loading_backdrop_shown ~= signature then
        local ok = pcall(mp.command_native, {
            name = "overlay-add", id = loading_cover_overlay_id, x = 0, y = 0,
            file = backdrop.file, offset = 0, fmt = "bgra",
            w = backdrop.w, h = backdrop.h, stride = backdrop.stride, dw = W, dh = H,
        })
        if not ok then
            remove_loading_cover()
            return false
        end
        state.loading_backdrop_shown = signature
    end
    -- A bitmap composed for another frame size is scaled meanwhile; ask once
    -- for one that matches so the clearing stays centred under the spinner.
    if backdrop.for_w ~= W or backdrop.for_h ~= H then
        local request = backdrop.key .. "|" .. tostring(W) .. "|" .. tostring(H)
        if state.loading_backdrop_requested ~= request then
            state.loading_backdrop_requested = request
            mp.commandv("script-message", "silo-loading-backdrop-request", backdrop.key, tostring(W), tostring(H))
        end
    end
    return true
end

-- A ring arc as one filled polygon (outer edge forward, inner edge back).
local function draw_ring_arc(ass, cx, cy, radius, thickness, start_angle, sweep, color, alpha)
    local steps = math.max(4, math.ceil(math.abs(sweep) / (math.pi / 18)))
    local outer, inner = radius, radius - thickness
    local points = {}
    for i = 0, steps do
        local a = start_angle + sweep * i / steps
        table.insert(points, string.format("%.1f %.1f", cx + math.cos(a) * outer, cy + math.sin(a) * outer))
    end
    for i = steps, 0, -1 do
        local a = start_angle + sweep * i / steps
        table.insert(points, string.format("%.1f %.1f", cx + math.cos(a) * inner, cy + math.sin(a) * inner))
    end
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format("{\\an7\\bord0\\shad0%s%s\\p1}m %s l %s{\\p0}",
        ass_color(color), ass_alpha(alpha), points[1], table.concat(points, " ", 2)))
end

render_playback_wait = function()
    if state.party_countdown or state.osc_disabled or state.live_tv.on or (not state.playback_loading and not state.playback_buffering and not state.transport_reloading) then
        remove_loading_cover()
        if state.playback_wait_overlay then
            state.playback_wait_overlay.data = ""
            state.playback_wait_overlay:update()
        end
        return
    end

    update_osd_dimensions()
    local W = state.osd_width
    local H = state.osd_height
    local sc = ui_scale()
    local ass = assdraw.ass_new()
    -- Ordinary cache waits deliberately carry no reconnect/catch-up wording.
    local party = state.watch_party
    local wait_label = nil
    if not state.playback_loading and party and party.visible and party.catching_up then wait_label = state.catching_up_label or "Catching up"
    elseif not state.playback_loading and (state.connection_outage or (party and party.visible and party.connection_state == "reconnecting")) then
        wait_label = state.reconnecting_label or "Reconnecting"
    end
    -- The 56px stall ring and its optional caption form one centred column.
    local cy = H / 2 - (wait_label and 19 * sc or 0)
    local covered = update_loading_cover(W, H)
    if state.playback_loading then
        if covered then
            draw_circle(ass, W / 2, H / 2, math.floor(loading_cover_disc_radius * sc), "000000", "00", 1.0)
        else
            draw_rect(ass, 0, 0, W, H, "000000", "00", 1.0)
        end
    else
        -- Over playing video: a dark disc keeps the ring visible on a light frame.
        draw_circle(ass, W / 2, cy, math.floor(28 * sc), "000000", "73", 1.0)
    end

    -- .hud-spinner: a 2.25rem ring, 20% white track, paper-coloured arc, 0.9s turn.
    local radius = (state.playback_loading and 18 or 26) * sc
    local thickness = math.max(2, (state.playback_loading and 3 or 4) * sc)
    local frame = math.max(0, state.playback_spinner_frame)
    draw_ring_arc(ass, W / 2, cy, radius, thickness, 0, math.pi, config.text_color, "CC")
    draw_ring_arc(ass, W / 2, cy, radius, thickness, math.pi, math.pi, config.text_color, "CC")
    draw_ring_arc(ass, W / 2, cy, radius, thickness, -math.pi / 2 + frame * (math.pi * 2 / 18),
        math.pi / 2, config.text_color, "00")

    if wait_label then
        local half = (13 + i18n.units(wait_label) * 3.2) * sc
        draw_rounded_rect(ass, W / 2 - half, H / 2 + 21 * sc, W / 2 + half, H / 2 + 47 * sc,
            13 * sc, "131010", "12", 1.0)
        draw_text(ass, W / 2, H / 2 + 34 * sc, ass_escape_text(wait_label),
            12 * sc, config.text_color, "00", 1.0, 5, nil, false, bolder_weight.label)
    end

    if not state.playback_wait_overlay then
        state.playback_wait_overlay = mp.create_osd_overlay("ass-events")
    end
    state.playback_wait_overlay.data = ass.text
    state.playback_wait_overlay.res_x = W
    state.playback_wait_overlay.res_y = H
    state.playback_wait_overlay.z = 90
    state.playback_wait_overlay:update()
end

render_translation_buffering = function()
    if state.osc_disabled or not state.translation_buffering then
        if state.translation_buffering_overlay then
            state.translation_buffering_overlay.data = ""
            state.translation_buffering_overlay:update()
        end
        return
    end

    update_osd_dimensions()
    local W = state.osd_width
    local H = state.osd_height
    local sc = ui_scale()
    local named = state.translation_buffering_label
    local label = (named and named ~= "" and named ~= "translated")
        and TF("web.player.subtitles.preparingTranslation", { label = named })
        or T("web.player.subtitles.preparingTranslated")
    local panel_w = math.floor(math.min(520, math.max(330, 150 + i18n.units(label) * 7)) * sc)
    label = truncate_display_text(label, panel_w - math.floor(60 * sc), math.floor(14 * sc))
    local panel_h = math.floor(48 * sc)
    local panel_x = (W - panel_w) / 2
    local panel_y = (H - panel_h) / 2
    local frames = { "\xe2\x97\x9c", "\xe2\x97\x9d", "\xe2\x97\x9e", "\xe2\x97\x9f" }
    local spinner = frames[(state.translation_spinner_frame % #frames) + 1]

    local ass = assdraw.ass_new()
    draw_rounded_rect(ass, panel_x, panel_y, panel_x + panel_w, panel_y + panel_h,
        math.floor(8 * sc), "000000", "33", 1.0)
    draw_text(ass, panel_x + math.floor(27 * sc), panel_y + panel_h / 2,
        spinner, math.floor(18 * sc), config.text_color, "00", 1.0, 5, nil, false)
    draw_text(ass, panel_x + math.floor(48 * sc), panel_y + panel_h / 2,
        ass_escape_text(label), math.floor(14 * sc), config.text_color, "00", 1.0, 4, nil, false, bolder_weight.label)

    if not state.translation_buffering_overlay then
        state.translation_buffering_overlay = mp.create_osd_overlay("ass-events")
    end
    state.translation_buffering_overlay.data = ass.text
    state.translation_buffering_overlay.res_x = W
    state.translation_buffering_overlay.res_y = H
    state.translation_buffering_overlay.z = 58
    state.translation_buffering_overlay:update()
end

-- Draw a pill "Next Episode ▶" button in the bottom-right corner above
-- the seek target, stacked above the Skip button if both are visible.
render_next_episode_button = function()
    if state.osc_disabled or not state.next_ep_visible then
        if state.next_ep_overlay then
            state.next_ep_overlay.data = ""
            state.next_ep_overlay:update()
        end
        state.next_ep_rect = nil
        return
    end

    local r = update_next_episode_button_rect()
    if not r then return end

    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height

    local sc = ui_scale()
    local fs = math.floor((config.stats_font_size + 2) * sc)

    -- Background (accent-tinted so it's distinct from the Skip button)
    draw_rounded_rect(ass, r.x, r.y, r.x + r.w, r.y + r.h,
        8, "FFFFFF", "30", 1.0)

    -- Top border highlight
    draw_rounded_rect(ass, r.x, r.y, r.x + r.w, r.y + 1,
        0, "FFFFFF", "60", 1.0)

    -- Label: "Next Episode ▶"
    draw_text(ass, r.x + r.w / 2, r.y + r.h / 2,
        ass_escape_text(truncate_display_text(T("web.player.controls.nextEpisode"), r.w - math.floor(36 * sc), fs)) .. " \xe2\x96\xb6",
        fs, config.text_color, "00", 1.0, 5, nil, true, bolder_weight.emphasis)

    if not state.next_ep_overlay then
        state.next_ep_overlay = mp.create_osd_overlay("ass-events")
    end
    state.next_ep_overlay.data = ass.text
    state.next_ep_overlay.res_x = W
    state.next_ep_overlay.res_y = H
    state.next_ep_overlay.z = 56  -- one above the skip button
    state.next_ep_overlay:update()
end

-- Pause center indicator: 64×64 circle bg-black/50 with a Play triangle.
-- Matches the webui player chrome (64x64 circle bg-black/50 + Play icon).
render_pause_indicator = function()
    -- A continuing reload's spinner owns the centre; its freeze is not a viewer pause.
    local should_show = state.pause and state.should_tick() and not state.live_tv.on and not state.live_tv.list_open()
        and not state.translation_buffering and not state.transport_reloading
        and state.current_alpha < 0.1 and not (state.touch_input and state.native_menu_request)

    if should_show == state.pause_indicator_shown then return end
    state.pause_indicator_shown = should_show

    if not should_show then
        if state.pause_indicator_overlay then
            state.pause_indicator_overlay.data = ""
            state.pause_indicator_overlay:update()
        end
        return
    end

    update_osd_dimensions()
    local ass = assdraw.ass_new()
    local W = state.osd_width
    local H = state.osd_height

    local cx = math.floor(W / 2)
    local cy = math.floor(H / 2)
    local r = 32

    -- Circle background (black 50% opacity)
    draw_rounded_rect(ass, cx - r, cy - r, cx + r, cy + r, r, "000000", "80", 1.0)

    -- Play triangle (white, centered with a slight right offset for optical balance)
    local tri_size = 18
    local ox = 3  -- slight right offset
    ass:new_event()
    ass:pos(0, 0)
    ass:append(string.format("{\\an7\\bord0\\shad0\\1c&HFFFFFF&\\1a&H00&\\p1}"))
    ass:draw_start()
    ass:move_to(cx - tri_size / 2 + ox, cy - tri_size)
    ass:line_to(cx + tri_size + ox, cy)
    ass:line_to(cx - tri_size / 2 + ox, cy + tri_size)
    ass:draw_stop()

    if not state.pause_indicator_overlay then
        state.pause_indicator_overlay = mp.create_osd_overlay("ass-events")
    end
    state.pause_indicator_overlay.data = ass.text
    state.pause_indicator_overlay.res_x = W
    state.pause_indicator_overlay.res_y = H
    state.pause_indicator_overlay.z = 40  -- below the skip/next buttons
    state.pause_indicator_overlay:update()
end

local function close_transport_menus(except)
    state.pressed_control = nil
    if except ~= "audio" and state.audio_menu_visible then
        state.audio_menu_visible = false
        render_audio_menu()
    end
    if except ~= "chapters" and state.chapter_menu_visible then
        state.chapter_menu_visible = false
        render_chapter_menu()
    end
    if except ~= "subtitles" and state.subtitle_menu_visible then
        state.subtitle_menu_visible = false
        render_subtitle_menu()
    end
    if except ~= "quality" and state.quality_menu_visible then
        state.quality_menu_visible = false
        render_quality_menu()
    end
end

local function current_keyboard_menu()
    if state.subtitle_menu_visible then return "subtitles", state.subtitle_menu_items end
    if state.quality_menu_visible then return "quality", state.quality_menu_rows end
    if state.audio_menu_visible then return "audio", state.audio_menu_items end
    if state.chapter_menu_visible then return "chapters", state.chapter_menu_items end
    return nil, {}
end

local function keyboard_menu_items(kind, source)
    local result = {}
    for _, item in ipairs(source or {}) do
        local include = kind == "audio" or kind == "chapters"
            or (kind == "quality" and (item.action == "version" or item.action == "quality"))
            or (kind == "subtitles" and (item.action == "off" or item.action == "select"
                or item.action == "delay" or item.action == "delay_reset"
                or item.action == "search" or item.action == "appearance" or item.action == "ai"
                or item.action == "sync" or item.action == "reset_timing" or item.action == "sync_reload"))
        if include then table.insert(result, item) end
    end
    return result
end

local function render_keyboard_menu(kind)
    if kind == "subtitles" then render_subtitle_menu()
    elseif kind == "quality" then render_quality_menu()
    elseif kind == "audio" then render_audio_menu()
    elseif kind == "chapters" then render_chapter_menu()
    end
end

local function move_keyboard_menu_focus(direction)
    local kind, raw_items = current_keyboard_menu()
    if not kind then return false end
    local items = keyboard_menu_items(kind, raw_items)
    if #items == 0 then return true end
    state.keyboard_menu_kind = kind

    -- Long lists are rendered through a bounded window. Shift that window at
    -- its focused edge so keyboard and controller users can reach every item,
    -- just as they can in the WebUI's scrollable menus.
    if direction == "next" then
        if kind == "subtitles" then
            local visible_tracks = 0
            for _, item in ipairs(raw_items) do
                if item.action == "select" then visible_tracks = visible_tracks + 1 end
            end
            local last_track_row = 1 + visible_tracks
            if state.keyboard_menu_index == last_track_row
                and state.subtitle_menu_offset + visible_tracks - 1 < #state.subtitle_tracks then
                state.subtitle_menu_offset = state.subtitle_menu_offset + 1
                render_subtitle_menu()
                return true
            end
        elseif kind == "audio" and state.keyboard_menu_index == #items then
            if state.audio_menu_offset + #items - 1 < #state.audio_tracks then
                state.audio_menu_offset = state.audio_menu_offset + 1
            else
                state.audio_menu_offset = 1
                state.keyboard_menu_index = 1
            end
            render_audio_menu()
            return true
        elseif kind == "chapters" and state.keyboard_menu_index == #items then
            if state.chapter_menu_offset + #items - 1 < #state.chapters then
                state.chapter_menu_offset = state.chapter_menu_offset + 1
            else
                state.chapter_menu_offset = 1
                state.keyboard_menu_index = 1
            end
            render_chapter_menu()
            return true
        end
    elseif direction == "previous" then
        if kind == "subtitles" and state.keyboard_menu_index == 2
            and state.subtitle_menu_offset > 1 then
            state.subtitle_menu_offset = state.subtitle_menu_offset - 1
            render_subtitle_menu()
            return true
        elseif kind == "audio" and state.keyboard_menu_index == 1 then
            if state.audio_menu_offset > 1 then
                state.audio_menu_offset = state.audio_menu_offset - 1
            else
                state.audio_menu_offset = #state.audio_tracks
                state.keyboard_menu_index = #items
            end
            render_audio_menu()
            return true
        elseif kind == "chapters" and state.keyboard_menu_index == 1 then
            if state.chapter_menu_offset > 1 then
                state.chapter_menu_offset = state.chapter_menu_offset - 1
            else
                state.chapter_menu_offset = #state.chapters
                state.keyboard_menu_index = #items
            end
            render_chapter_menu()
            return true
        end
    end

    if direction == "home" then
        if kind == "audio" then state.audio_menu_offset = 1 end
        if kind == "chapters" then state.chapter_menu_offset = 1 end
        state.keyboard_menu_index = 1
    elseif direction == "end" then
        if kind == "audio" then state.audio_menu_offset = #state.audio_tracks end
        if kind == "chapters" then state.chapter_menu_offset = #state.chapters end
        state.keyboard_menu_index = #items
    elseif direction == "next" then
        state.keyboard_menu_index = state.keyboard_menu_index < 1 and 1
            or state.keyboard_menu_index < #items
            and state.keyboard_menu_index + 1 or 1
    else
        state.keyboard_menu_index = state.keyboard_menu_index > 1
            and state.keyboard_menu_index - 1 or #items
    end
    render_keyboard_menu(kind)
    return true
end

local function activate_keyboard_menu_item()
    local kind, raw_items = current_keyboard_menu()
    if not kind then return false end
    local items = keyboard_menu_items(kind, raw_items)
    local item = items[state.keyboard_menu_index]
    if not item then return true end
    if item.disabled then return true end
    if kind == "subtitles" then
        if item.action == "sync" or item.action == "reset_timing" or item.action == "sync_reload" then
            if not item.disabled then
                local intent = item.action == "sync" and "silo-subtitle-sync" or item.action == "reset_timing" and "silo-subtitle-reset-timing" or "silo-subtitle-sync-reload"
                mp.commandv("script-message", intent, item.key or "")
            end
            return true
        elseif item.action == "off" then
            mp.commandv("script-message", "silo-subtitle-select", "-1")
        elseif item.action == "select" and not item.disabled then
            mp.commandv("script-message", "silo-subtitle-select", tostring(item.index))
        elseif item.action == "search" then
            state.restore_subtitle_focus_after_dialog = state.controller_focus_name == "btn_cc"
            mp.commandv("script-message", "silo-subtitle-search")
        elseif item.action == "appearance" then
            state.restore_subtitle_focus_after_dialog = state.controller_focus_name == "btn_cc"
            mp.commandv("script-message", "silo-subtitle-appearance")
        elseif item.action == "ai" then
            state.restore_subtitle_focus_after_dialog = state.controller_focus_name == "btn_cc"
            mp.commandv("script-message", "silo-subtitle-ai")
        elseif item.action == "delay" then
            local current = mp.get_property_number("sub-delay") or 0
            set_subtitle_offset_ms((current + item.delta) * 1000)
            render_subtitle_menu()
            return true
        elseif item.action == "delay_reset" then
            set_subtitle_offset_ms(0)
            render_subtitle_menu()
            return true
        end
        state.subtitle_menu_visible = false
        render_subtitle_menu()
    elseif kind == "quality" then
        if item.action == "version" then
            mp.commandv("script-message", "silo-version-select", tostring(item.file_id))
        else
            state.quality_switching = true
            mp.commandv("script-message", "silo-quality-select", item.tier_id)
        end
        state.quality_menu_visible = false
        render_quality_menu()
    elseif kind == "audio" then
        mp.commandv("script-message", "silo-audio-select", tostring(item.index))
        state.audio_menu_visible = false
        render_audio_menu()
    elseif kind == "chapters" then
        seek_and_resume(item.start_seconds, "absolute+keyframes")
        state.chapter_menu_visible = false
        render_chapter_menu()
    end
    state.keyboard_menu_kind = nil
    state.keyboard_menu_index = -1
    return true
end

local function close_keyboard_surface()
    if native_menu_input("cancel") then return true end
    if state.playback_failure_visible then
        invoke_playback_failure_action("exit")
        return true
    end
    if state.watch_party_end_confirm then
        state.watch_party_end_confirm = false
        request_tick()
        return true
    end
    if state.compact_menu_visible then state.compact_menu_visible = false; state.controller_focus_name = "btn_more"; request_tick(); return true end
    local kind = current_keyboard_menu()
    if kind then
        close_transport_menus(nil)
        state.keyboard_menu_kind = nil
        state.keyboard_menu_index = -1
        return true
    end
    if state.companion and state.companion.open then
        mp.commandv("script-message", "silo-companion-close", "true")
        return true
    end
    if state.stats_visible then
        state.stats_visible = false
        render_stats()
        return true
    end
    return false
end

local function set_keyboard_transport_menu(kind, visible)
    state.keyboard_menu_kind = visible and kind or nil
    state.keyboard_menu_index = -1
end

local function open_native_menu(kind, keyboard)
    local scope = state['native_' .. kind .. '_scope']
    if kind == 'audio' then
        if not state.native_audio_capable or state.native_audio_legacy then return false end
        if not scope then return true end
    elseif not scope then return false end
    if kind == 'party' and (state.playback_failure_visible or not state.watch_party or not state.watch_party.visible) then return true end
    if state.native_menu_request or native_dialog_active() or (kind == "audio" and #state.audio_tracks <= 1)
        or (kind == "chapters" and #state.chapters == 0) or state.osc_disabled
        or state.playback_loading or state.post_roll_active or state.playback_failure_visible
        or state.native_menu_sequence >= 9007199254740991 then return true end
    compute_layout()
    local opener = ({audio='btn_audio', subtitle='btn_cc', quality='btn_quality', chapters='btn_chapters', speed='btn_quality', more='btn_more', party='btn_party'})[kind]
    local anchor = state.layout[opener] or state.layout.btn_more
    if not anchor then return true end
    close_transport_menus(nil)
    state.compact_menu_visible = false
    state.dragging_seek = false
    state.dragging_volume = false
    state.native_speed_handoff = nil
    state.native_menu_sequence = state.native_menu_sequence + 1
    local request = {
        owner = scope, kind = kind,
        opener = state.layout[opener] and opener or "btn_more",
        sequence = state.native_menu_sequence,
        focus_name = keyboard and (state.layout[opener] and opener or "btn_more") or nil,
    }
    -- The native surface now owns input. Do not leave the old pointer/focus
    -- looking active under it; fresh video mouse messages resume after close.
    state.mouse_x, state.mouse_y = -1, -1
    state.mouse_in_window, state.mouse_in_bar = false, false
    state.controller_focus_name = nil
    state.pressed_control = nil
    state.native_menu_request = request
    render_pause_indicator()
    -- Retain the opening gesture through its release, even if Escape closes
    -- the host first. Only a fresh pointer-down starts a new video gesture.
    if not keyboard then state.native_menu_pointer_block = request end
    if kind == "more" then
        -- More lists only what its rail does not already show.
        -- A full rail always has a volume slider: in the row, or risen above the mute button.
        local layout = state.layout.compact and "compact"
            or ((state.layout.volume_inline or state.layout.volume_pop) and "full" or "full-novolume")
        mp.commandv("script-message", "silo-native-more-open", request.owner, tostring(request.sequence),
            tostring(anchor.x), tostring(anchor.y), tostring(anchor.w), tostring(anchor.h),
            tostring(state.osd_width), tostring(state.osd_height), layout)
    else
        mp.commandv("script-message", "silo-native-" .. kind .. "-open", request.owner, tostring(request.sequence),
            tostring(anchor.x), tostring(anchor.y), tostring(anchor.w), tostring(anchor.h),
            tostring(state.osd_width), tostring(state.osd_height))
    end
    request_tick()
    return true
end

-- Playback Info is the OSC's own top-left panel in every playback state. It
-- never opens a native menu anchored to the utility rail. It does not open
-- while the host has disabled the OSC: the surface that owns input then
-- (Playing Next, minimized) has no pointer route to the panel's close button.
local function toggle_stats()
    if state.native_menu_request or (state.live_tv.on and not state.stats_visible and not state.live_tv.info_offered()) then return end
    if state.osc_disabled and not state.stats_visible then return end
    state.stats_visible = not state.stats_visible
    if state.stats_visible then state.stats_scroll_offset = 0; state.stats_rows_sent = nil end
    render_stats()
end

-- An overflowing Playback Info panel scrolls from the keyboard and controller
-- as well as the wheel, so its lower rows stay reachable without a pointer.
-- Returns false when the panel is closed, already shows every row, or is
-- already at the requested edge, so volume and focus keys keep working.
local function scroll_stats(action)
    if not state.stats_visible or (state.stats_scroll_max or 0) <= 0 then return false end
    local step = math.max(20, math.floor(40 * ui_scale()))
    local offset = state.stats_scroll_offset or 0
    if action == "home" then offset = 0
    elseif action == "end" then offset = state.stats_scroll_max
    elseif action == "up" then offset = offset - step
    else offset = offset + step end
    offset = clamp(offset, 0, state.stats_scroll_max)
    if offset == (state.stats_scroll_offset or 0) then return false end
    state.stats_scroll_offset = offset
    render_stats()
    return true
end

local function toggle_transport_menu_from_button(mx, my)
    compute_layout()
    local L = state.layout

    if L.btn_audio and point_in_rect(mx, my, L.btn_audio) and #state.audio_tracks > 1 then
        if open_native_menu("audio") then return true end
        local opening = not state.audio_menu_visible
        close_transport_menus("audio")
        state.audio_menu_visible = opening
        set_keyboard_transport_menu("audio", opening)
        render_audio_menu()
        return true
    end

    if L.btn_chapters and point_in_rect(mx, my, L.btn_chapters) and #state.chapters > 0 then
        if open_native_menu("chapters") then return true end
        local opening = not state.chapter_menu_visible
        close_transport_menus("chapters")
        state.chapter_menu_visible = opening
        set_keyboard_transport_menu("chapters", opening)
        render_chapter_menu()
        return true
    end

    if L.btn_cc and point_in_rect(mx, my, L.btn_cc) then
        if open_native_menu("subtitle") then return true end
        local opening = not state.subtitle_menu_visible
        close_transport_menus("subtitles")
        state.subtitle_menu_visible = opening
        set_keyboard_transport_menu("subtitles", opening)
        render_subtitle_menu()
        return true
    end

    if L.btn_quality and point_in_rect(mx, my, L.btn_quality) then
        if open_native_menu("quality") then return true end
        local opening = not state.quality_menu_visible
        close_transport_menus("quality")
        state.quality_menu_visible = opening
        set_keyboard_transport_menu("quality", opening)
        render_quality_menu()
        return true
    end

    return false
end

local function focusable_transport_controls()
    if state.live_tv.list_open() then return {} end
    compute_layout()
    if state.live_tv.on then return state.live_tv.focusable() end
    local L = state.layout
    local result = {}
    local function add(name)
        if L[name] and hud_control_enabled(name) then table.insert(result, name) end
    end

    if state.compact_menu_visible then
        for _, item in ipairs(state.compact_menu_items or {}) do
            if hud_control_enabled(item.name) then table.insert(result, "overflow_" .. item.name) end
        end
        return result
    end
    if state.companion_chip_rect() then add("btn_chip") end
    add("btn_back")
    add("btn_back_x")
    -- Match the visual left-to-right order of the WebUI player HUD.
    add("btn_prev_ep")
    add("btn_skip_back")
    add("btn_play")
    add("btn_skip_fwd")
    add("btn_next_ep")
    add("btn_volume")
    if L.volume_inline or L.volume_pop then table.insert(result, "volume_slider") end
    add("btn_audio")
    add("btn_cc")
    add("btn_chapters")
    add("btn_companion")
    add("btn_quality")
    add("btn_more")
    add("btn_fullscreen")
    add("btn_party")
    for _, name in ipairs(state.live_tv.program and state.live_tv.program_names or {}) do add(name) end
    return result
end

function state.adjust_focused_volume(key)
    local L = state.layout
    if state.controller_focus_name ~= "volume_slider" or not (L.volume_inline or L.volume_pop) then return false end
    local value = mp.get_property_number("volume", 100)
    if key == "home" then value = 0
    elseif key == "end" then value = 100
    else value = clamp(value + ((key == "up" or key == "right") and 5 or -5), 0, 100) end
    mp.commandv("set", "mute", "no")
    mp.commandv("set", "volume", tostring(value))
    show_osc()
    request_tick()
    return true
end

local function move_controller_focus(direction)
    if native_menu_input(direction) then return true end
    if state.party_countdown then
        local actions = state.party_countdown_actions or {}
        if #actions == 0 then return true end
        local index = 0
        for i, item in ipairs(actions) do
            if item.id == state.party_countdown_focus then index = i; break end
        end
        if index == 0 then index = 1
        elseif direction == "left" or direction == "up" then index = index > 1 and index - 1 or #actions
        else index = index < #actions and index + 1 or 1 end
        state.party_countdown_focus = actions[index].id
        render_osc()
        return true
    end
    if state.playback_failure_visible then
        return move_playback_failure_focus((direction == "up" or direction == "left") and "previous" or nil)
    end
    if move_buffering_quality_focus() then return true end
    if current_keyboard_menu() then
        if direction == "up" or direction == "left" then
            return move_keyboard_menu_focus("previous")
        end
        return move_keyboard_menu_focus("next")
    end
    if (direction == "up" or direction == "down") and scroll_stats(direction) then return true end

    local controls = focusable_transport_controls()
    if #controls == 0 then return false end
    local current = 0
    for index, name in ipairs(controls) do
        if name == state.controller_focus_name then
            current = index
            break
        end
    end
    if current == 0 then
        for index, name in ipairs(controls) do
            if name == "btn_play" then current = index break end
        end
        if current == 0 then current = 1 end
    elseif direction == "left" or direction == "up" then
        current = current > 1 and current - 1 or #controls
    else
        current = current < #controls and current + 1 or 1
    end
    state.controller_focus_name = controls[current]
    show_osc()
    request_tick()
    return true
end

local function open_transport_menu_from_controller(kind, keyboard)
    if keyboard == nil then keyboard = true end
    if (kind == "audio" and #state.audio_tracks <= 1)
        or (kind == "chapters" and #state.chapters == 0) then return end
    close_transport_menus(kind)
    if kind == "audio" then
        if #state.audio_tracks <= 1 then return end
        if open_native_menu("audio", keyboard) then return end
        state.audio_menu_visible = not state.audio_menu_visible
        set_keyboard_transport_menu(kind, state.audio_menu_visible)
        render_audio_menu()
    elseif kind == "chapters" then
        if open_native_menu("chapters", keyboard) then return end
        state.chapter_menu_visible = not state.chapter_menu_visible
        set_keyboard_transport_menu(kind, state.chapter_menu_visible)
        render_chapter_menu()
    elseif kind == "subtitles" then
        if open_native_menu("subtitle", true) then return end
        state.subtitle_menu_visible = not state.subtitle_menu_visible
        set_keyboard_transport_menu(kind, state.subtitle_menu_visible)
        render_subtitle_menu()
    elseif kind == "quality" then
        if open_native_menu("quality", true) then return end
        state.quality_menu_visible = not state.quality_menu_visible
        set_keyboard_transport_menu(kind, state.quality_menu_visible)
        render_quality_menu()
    end
    if keyboard and current_keyboard_menu() then
        move_keyboard_menu_focus("next")
    end
end

local function toggle_video_fit()
    mp.set_property_number("panscan", mp.get_property_number("panscan", 0) > 0 and 0 or 1)
end

local function activate_utility_control(name, keyboard)
    if name == "btn_fill" then
        toggle_video_fit()
    elseif name == "btn_volume_down" or name == "btn_volume_up" then
        local volume = clamp(mp.get_property_number("volume", 100) + (name == "btn_volume_up" and 10 or -10), 0, 100)
        mp.set_property_number("volume", volume)
        mp.commandv("script-message", "silo-volume-changed", tostring(volume))
    elseif name == "btn_volume" then
        mp.commandv("cycle", "mute")
    elseif name == "btn_audio" then
        open_transport_menu_from_controller("audio", keyboard)
    elseif name == "btn_chapters" then
        open_transport_menu_from_controller("chapters", keyboard)
    elseif name == "btn_stats" then
        toggle_stats()
    elseif name == "btn_pip" then
        mp.commandv("script-message", "silo-pip-toggle")
    elseif name == "btn_report" then
        if not state.report_available then return false end
        mp.commandv("script-message", "silo-report-problem")
    elseif name == "btn_markers" then
        mp.commandv("script-message", "silo-marker-edit-toggle", keyboard and "true" or "false")
    else
        return false
    end
    show_osc()
    request_tick()
    return true
end

-- Pointer callers already hit-tested floating prompts; dispatch their named
-- control without applying keyboard/controller prompt precedence again.
local function activate_transport_control(name, keyboard)
    if keyboard == nil then keyboard = true end
    -- A stale focus or compact-menu row cannot re-enable an unavailable action.
    if not hud_control_enabled(name) then return true end
    if state.live_tv.on or name:sub(1, 8) == "btn_live" then return state.live_tv.activate(name) end

    if name:sub(1, 9) == "overflow_" then name = name:sub(10); state.compact_menu_visible = false end
    if activate_utility_control(name, keyboard) then
        -- The native request owns only this opening gesture. A legacy action
        -- still needs the ordinary video-click suppression interval.
        if not keyboard and not state.native_menu_request then consume_video_click() end
        return true
    end
    if name == "btn_party" then
        open_native_menu("party", keyboard)
    elseif state.companion_action(name, keyboard) then
        state.controller_focus_name = nil
    elseif name == "btn_more" then
        if open_native_menu("more", keyboard) then return true end
        state.compact_menu_visible = not state.compact_menu_visible

    elseif name == "btn_prev_ep" then
        state.prev_ep_available = false
        mp.commandv("script-message", "silo-prev-episode")
    elseif name == "btn_skip_back" then
        seek_relative_and_resume(-state.video_skip_back)
    elseif name == "btn_play" then
        mp.commandv("script-message", "silo-pause-toggle")
    elseif name == "btn_skip_fwd" then
        seek_relative_and_resume(state.video_skip_forward)
    elseif name == "btn_next_ep" then
        state.next_ep_visible = false
        state.next_ep_available = false
        render_next_episode_button()
        request_next_episode("viewer")
    elseif name == "btn_cc" then
        open_transport_menu_from_controller("subtitles", keyboard)
    elseif name == "btn_quality" then
        open_transport_menu_from_controller("quality", keyboard)
    elseif name == "btn_fullscreen" then
        mp.commandv("script-message", "silo-fullscreen-toggle")
    end
    if not keyboard and not state.native_menu_request then consume_video_click() end
    show_osc()
    request_tick()
    return true
end

function state.activate_timed_skip()
    if not state.skip_visible or not state.skip_timed or state.osc_disabled or state.post_roll_active or state.live_tv.on
        or state.live_tv.list_open() or state.party_countdown or state.playback_failure_visible
        or state.native_menu_request or native_dialog_active() or current_keyboard_menu()
        or state.compact_menu_visible or state.stats_visible or state.watch_party_end_confirm
        or state.marker_edit or state.controller_focus_name or state.dragging_seek or state.dragging_volume
        or state.pressed_control then return false end
    state.request_marker_skip(state.skip_offer, false)
    return true
end

local function activate_controller_focus()
    if state.live_tv.list_open() then return true end
    if native_menu_input("activate") then return true end
    if state.party_countdown then
        for _, item in ipairs(state.party_countdown_actions or {}) do
            if item.id == state.party_countdown_focus then
                mp.commandv("script-message", "silo-watch-party-action", item.action)
                return true
            end
        end
        return move_controller_focus("next")
    end
    -- A focused Party opener expresses that intent. It must never run a
    -- buffering/failure action merely because that unrelated surface appeared.
    if state.controller_focus_name == 'btn_party' then return open_native_menu('party', true) end
    if state.controller_focus_name == 'btn_quality' and state.native_speed_scope then
        -- The failure scrim owns playback; consume the settings intent without retrying.
        if state.playback_failure_visible then return true end
        return open_native_menu('quality', true)
    end
    if state.playback_failure_visible then
        return invoke_playback_failure_action(state.playback_failure_focus)
    end
    local buffering_action = (state.buffering_quality_actions or {})[state.buffering_quality_focus or 1]
    if buffering_action and buffering_quality_action(buffering_action.action) then return true end
    if state.activate_timed_skip() then return true end
    if not state.controller_focus_name then
        move_controller_focus("next")
        return true
    end
    return activate_transport_control(state.controller_focus_name, true)
end

-- Return whether the slider area consumed the press and which drag actually started.
-- A double press may only re-grab the same slider, never dispatch a button.
function state.press_slider(mx, my, expected)
    local L, live = state.layout, state.live_tv
    if live.on and (live.cover.on or live.browsing) then return false end

    -- The risen slider and its padding sit above the seek target.
    local pill = not live.on and open_volume_pill(L)
    local vb = L.volume_inline or (pill and L.volume_pop)
    if vb and point_in_rect(mx, my, state.volume_slider_rect(vb)) then
        local name = live.on and "live_volume" or "volume"
        if expected and expected ~= name then return true end
        L.volume_bar = vb -- Drag movement can arrive before the next render.
        state.dragging_volume = true
        state.volume_drag_val = clamp((mx - vb.x) / vb.w, 0, 1) * 100
        if state.mute then mp.commandv("set", "mute", "no") end
        mp.commandv("set", "volume", tostring(state.volume_drag_val))
        return true, name
    end
    if pill and point_in_rect(mx, my, pill) then return true end

    if live.on and live.on_bar(mx, my) then
        if expected and expected ~= "live" then return true end
        state.dragging_seek = true
        consume_video_click()
        show_osc()
        return true, "live"
    end
    local edge = state.marker_handle_at(mx, my)
    if edge then
        if expected and expected ~= "marker" then return true end
        state.marker_edge_drag, state.marker_press_x = edge, mx
        consume_video_click()
        show_osc()
        return true, "marker"
    end
    local sb = L.seek_bar
    if sb and point_in_rect(mx, my, sb) then
        if expected and expected ~= "seek" then return true end
        if state.watch_party and state.watch_party.can_seek == false then return true end
        state.dragging_seek = true
        state.seek_drag_pos = clamp((mx - sb.x1) / (sb.x2 - sb.x1), 0, 1)
        return true, "seek"
    end
    return false
end

local function handle_mouse_down()
    if state.live_tv.on and state.dragging_seek then state.live_tv.cancel_drag() end
    if state.native_menu_request or native_dialog_active() then return end
    state.pressed_control = nil
    state.controller_focus_name = nil
    local mx = state.mouse_x
    local my = state.mouse_y

    if state.playback_failure_visible then
        consume_video_click()
        for _, item in ipairs(state.playback_failure_actions or {}) do
            if point_in_rect(mx, my, item) then
                invoke_playback_failure_action(item.action)
                return
            end
        end
        -- The scrim owns every click, including clicks outside the card, so
        -- the hidden seek bar and video surface can never receive input.
        return
    end

    if state.party_countdown then
        consume_video_click()
        for _, item in ipairs(state.party_countdown_actions or {}) do
            if point_in_rect(mx, my, item) then
                mp.commandv("script-message", "silo-watch-party-action", item.action)
                break
            end
        end
        return
    end

    if state.osc_disabled or state.live_tv.list_open() then return end
    if state.live_tv.on then return state.live_tv.mouse_down(mx, my) end

    -- The buffering-quality card (z=85) is drawn over Playback Info (z=60).
    for _, item in ipairs(state.buffering_quality_actions or {}) do
        if point_in_rect(mx, my, item) then
            consume_video_click()
            buffering_quality_action(item.action)
            return
        end
    end

    -- A tall quality list (z=70) can cover the transport buttons and floating prompts.
    if state.quality_menu_visible then
        for _, item in ipairs(state.quality_menu_items) do
            if point_in_rect(mx, my, item) then
                consume_video_click()
                if item.action == "version" then
                    mp.commandv("script-message", "silo-version-select", tostring(item.file_id))
                elseif item.action == "quality" then
                    state.quality_switching = true
                    mp.commandv("script-message", "silo-quality-select", item.tier_id)
                end
                state.quality_menu_visible = false
                render_quality_menu()
                return
            end
        end
    end

    -- Playback Info (z=60) is drawn over the Watch Party card (z=50) and the
    -- skip, next-episode and countdown surfaces (z=55-57). A wide two-column
    -- panel can cover them, so the visible panel and its close button take
    -- the click before any hidden target beneath them. Rows of an open
    -- legacy transport menu (z=70) are drawn over the panel and keep theirs.
    local on_legacy_menu_item = false
    for _, menu in ipairs({
        { state.audio_menu_visible, state.audio_menu_items },
        { state.chapter_menu_visible, state.chapter_menu_items },
        { state.subtitle_menu_visible, state.subtitle_menu_items },
    }) do
        if menu[1] then
            for _, item in ipairs(menu[2] or {}) do
                if point_in_rect(mx, my, item) then on_legacy_menu_item = true end
            end
        end
    end
    if state.stats_visible and state.stats_close_rect and not on_legacy_menu_item and
        point_in_rect(mx, my, state.stats_close_rect) then
        consume_video_click()
        state.stats_visible = false
        render_stats()
        return
    end
    if state.stats_visible and state.stats_panel_rect and not on_legacy_menu_item and
        point_in_rect(mx, my, state.stats_panel_rect) then
        -- The panel's top edge overlaps the Minimize/Exit chrome and a tall
        -- column can reach the seek band. While the HUD takes input, those
        -- controls keep their own gestures instead of a silently eaten click.
        if hud_input_available() then
            compute_layout()
            local L = state.layout
            for _, name in ipairs({ "btn_minimize", "btn_exit" }) do
                local rect = L[name]
                if rect and hud_interaction(name, rect) ~= "disabled" and point_in_rect(mx, my, rect) then
                    state.pressed_control = name
                    consume_video_click()
                    show_osc()
                    request_tick()
                    return
                end
            end
            local sb = L.seek_bar
            local pill = open_volume_pill(L)
            local slider = state.volume_slider_rect(L.volume_inline or (pill and L.volume_pop))
            if sb and point_in_rect(mx, my, sb) and not (pill and point_in_rect(mx, my, pill))
                and not (slider and point_in_rect(mx, my, slider)) then
                state.marker_edge_drag = state.marker_handle_at(mx, my)
                if state.marker_edge_drag then state.marker_press_x = mx; return "marker" end
                state.dragging_seek = true
                state.seek_drag_pos = clamp((mx - sb.x1) / (sb.x2 - sb.x1), 0, 1)
                return "seek"
            end
        end
        -- A panel clipped to its maximum height also reaches the transport
        -- row, utility rail and volume bar. Like the Watch Party opener, they
        -- are drawn beneath the panel (z=50), so the panel owns the click.
        consume_video_click()
        return
    end

    -- The opener's geometry is authoritative before the next ASS paint.
    -- Room/scope messages and a pointer gesture can arrive in the same frame.
    if state.native_party_scope and state.watch_party and state.watch_party.visible then
        compute_layout()
        if state.layout.btn_party and point_in_rect(mx, my, state.layout.btn_party) then
            open_native_menu('party')
            return
        end
    end

    local next_action = point_on_next_episode_countdown_action(mx, my)
    if next_action then
        consume_video_click()
        state.next_ep_countdown_active = false
        if next_action == "cancel" then
            state.next_ep_countdown_cancelled = true
        else
            state.next_ep_available = false
            state.next_ep_visible = false
            render_next_episode_button()
            request_next_episode("viewer")
        end
        render_next_episode_countdown()
        return
    end

    if state.point_on_companion_chip(mx, my) then
        consume_video_click()
        state.companion_action("btn_chip", false)
        return
    end

    -- Marker skip pill
    if state.skip_offer and point_on_skip_button(mx, my) then
        consume_video_click()
        state.request_marker_skip(state.skip_offer, false)
        return
    end

    -- Next Episode button — tell the host to advance immediately. The
    -- host owns ContinuePlayingNextAsync which tears down the current
    -- session and starts the next episode.
    if point_on_next_episode_button(mx, my) then
        consume_video_click()
        state.next_ep_visible = false
        state.next_ep_available = false
        render_next_episode_button()
        request_next_episode("viewer")
        return
    end

    -- Watch Party host actions live in the same top-right panel as the WebUI.
    for _, item in ipairs(state.watch_party_actions or {}) do
        if point_in_rect(mx, my, item) then
            consume_video_click()
            if item.action == "native-party" then
                open_native_menu("party")
            elseif item.action == "end" then
                state.watch_party_end_confirm = true
                request_tick()
            elseif item.action == "cancel-end" then
                state.watch_party_end_confirm = false
                request_tick()
            elseif item.action == "confirm-end" then
                state.watch_party_end_confirm = false
                mp.commandv("script-message", "silo-watch-party-action", "end")
                request_tick()
            else
                mp.commandv("script-message", "silo-watch-party-action", item.action)
            end
            return
        end
    end
    if state.watch_party_end_confirm then
        consume_video_click()
        return
    end

    if state.compact_menu_visible then
        for _, item in ipairs(state.compact_menu_items or {}) do
            if point_in_rect(mx, my, item) then
                activate_transport_control("overflow_" .. item.name, false)
                -- Native handoff owns this gesture through its release; do not
                -- also suppress a fresh click with the legacy timeout.
                if not state.native_menu_request then consume_video_click() end
                return
            end
        end
        state.compact_menu_visible = false
        consume_video_click(); request_tick(); return
    end
    if hud_input_available() and state.layout.btn_more and point_in_rect(mx, my, state.layout.btn_more) then
        activate_transport_control("btn_more", false)
        if not state.native_menu_request then consume_video_click() end
        return
    end
    if hud_input_available() and state.layout.btn_fill and point_in_rect(mx, my, state.layout.btn_fill) then
        state.pressed_control = "btn_fill"
        consume_video_click()
        toggle_video_fit()
        show_osc()
        request_tick()
        return
    end

    -- Audio menu click handling
    if state.audio_menu_visible then
        consume_video_click()
        for _, item in ipairs(state.audio_menu_items) do
            if point_in_rect(mx, my, item) then
                mp.commandv("script-message", "silo-audio-select", tostring(item.index))
                state.active_audio = item.index
                state.audio_menu_visible = false
                render_audio_menu()
                return
            end
        end
        if toggle_transport_menu_from_button(mx, my) then return end
        state.audio_menu_visible = false
        render_audio_menu()
        return
    end

    -- Chapter menu click handling
    if state.chapter_menu_visible then
        consume_video_click()
        for _, item in ipairs(state.chapter_menu_items) do
            if point_in_rect(mx, my, item) then
                seek_and_resume(item.start_seconds, "absolute+keyframes")
                state.chapter_menu_visible = false
                render_chapter_menu()
                return
            end
        end
        if toggle_transport_menu_from_button(mx, my) then return end
        state.chapter_menu_visible = false
        render_chapter_menu()
        return
    end

    -- Subtitle menu click handling
    if state.subtitle_menu_visible then
        -- Selection closes the popup on mouse-down. The native window still
        -- sends osc-video-click on mouse-up, so this menu must retain the
        -- click even after its visible flag has been cleared.
        consume_video_click()
        for _, item in ipairs(state.subtitle_menu_items) do
            if point_in_rect(mx, my, item) then
                if item.disabled then return end
                if item.action == "sync" or item.action == "reset_timing" or item.action == "sync_reload" then
                    if not item.disabled then
                        local intent = item.action == "sync" and "silo-subtitle-sync" or item.action == "reset_timing" and "silo-subtitle-reset-timing" or "silo-subtitle-sync-reload"
                        mp.commandv("script-message", intent, item.key or "")
                    end
                    return
                elseif item.action == "off" then
                    mp.commandv("script-message", "silo-subtitle-select", "-1")
                elseif item.action == "select" and not item.disabled then
                    mp.commandv("script-message", "silo-subtitle-select", tostring(item.index))
                elseif item.action == "search" then
                    state.restore_subtitle_focus_after_dialog = state.controller_focus_name == "btn_cc"
                    mp.commandv("script-message", "silo-subtitle-search")
                elseif item.action == "appearance" then
                    state.restore_subtitle_focus_after_dialog = state.controller_focus_name == "btn_cc"
                    mp.commandv("script-message", "silo-subtitle-appearance")
                elseif item.action == "ai" then
                    state.restore_subtitle_focus_after_dialog = state.controller_focus_name == "btn_cc"
                    mp.commandv("script-message", "silo-subtitle-ai")
                elseif item.action == "delay" then
                    local current = mp.get_property_number("sub-delay") or 0
                    set_subtitle_offset_ms((current + item.delta) * 1000)
                elseif item.action == "delay_reset" then
                    set_subtitle_offset_ms(0)
                end
                -- Delay controls in the WebUI are an interactive rail. Keep
                -- the menu open so repeated +/-100 ms adjustments and Reset
                -- are possible without reopening the popup after every click.
                if item.action == "delay" or item.action == "delay_reset" then
                    render_subtitle_menu()
                else
                    state.subtitle_menu_visible = false
                    render_subtitle_menu()
                end
                return
            end
        end
        -- Click outside menu — close it
        if toggle_transport_menu_from_button(mx, my) then return end
        state.subtitle_menu_visible = false
        render_subtitle_menu()
        return
    end

    -- Click outside the quality list.
    if state.quality_menu_visible then
        consume_video_click()
        if toggle_transport_menu_from_button(mx, my) then return end
        state.quality_menu_visible = false
        render_quality_menu()
        return
    end

    if state.current_alpha < 0.1 then return end

    compute_layout()
    local L = state.layout

    -- Record pressed feedback for buttons.
    for name, rect in pairs(L) do
        if name:sub(1, 4) == "btn_" and hud_interaction(name, rect) ~= "disabled"
            and point_in_rect(mx, my, rect) then
            state.pressed_control = name
            request_tick()
            break
        end
    end

    if state.live_tv.press_program(mx, my) then return end

    local handled, slider = state.press_slider(mx, my)
    if handled then return slider end

    for _, name in ipairs({ "btn_companion", "btn_back_x", "btn_back" }) do
        if L[name] and point_in_rect(mx, my, L[name]) then
            consume_video_click()
            state.companion_action(name, false)
            show_osc()
            return
        end
    end

    -- Check play/pause
    if L.btn_play and point_in_rect(mx, my, L.btn_play) then
        mp.commandv("script-message", "silo-pause-toggle")
        return
    end

    -- Check skip back
    if L.btn_skip_back and point_in_rect(mx, my, L.btn_skip_back) then
        seek_relative_and_resume(-state.video_skip_back)
        return
    end

    if L.btn_prev_ep and point_in_rect(mx, my, L.btn_prev_ep) then
        state.prev_ep_available = false
        mp.commandv("script-message", "silo-prev-episode")
        return
    end

    -- Check skip forward
    if L.btn_skip_fwd and point_in_rect(mx, my, L.btn_skip_fwd) then
        seek_relative_and_resume(state.video_skip_forward)
        return
    end

    -- Series context reserves the matching next-episode slot to the right of
    -- the transport cluster, mirroring the WebUI's symmetric layout.
    if L.btn_next_ep and point_in_rect(mx, my, L.btn_next_ep) then
        state.next_ep_visible = false
        state.next_ep_available = false
        render_next_episode_button()
        request_next_episode("viewer")
        return
    end

    -- Check transport menus.
    if toggle_transport_menu_from_button(mx, my) then return end

    -- Check stats toggle
    if L.btn_stats and point_in_rect(mx, my, L.btn_stats) then
        toggle_stats()
        return
    end

    -- Check volume icon (toggle mute)
    if L.btn_volume and point_in_rect(mx, my, L.btn_volume) then
        mp.commandv("cycle", "mute")
        return
    end

    -- Window actions retire the surface. Hold it until the same button's release.
    if state.pressed_control == "btn_minimize" or state.pressed_control == "btn_exit" then
        consume_video_click()
        -- A press accepted during fade-out owns a visible surface until release.
        show_osc()
        return
    end

    -- Check fullscreen
    if L.btn_fullscreen and point_in_rect(mx, my, L.btn_fullscreen) then
        mp.commandv("script-message", "silo-fullscreen-toggle")
        return
    end

    if L.btn_pip and point_in_rect(mx, my, L.btn_pip) then
        mp.commandv("script-message", "silo-pip-toggle")
        return
    end

end

local function handle_mouse_down_right()
    state.first_slider = nil
    if state.native_menu_request or native_dialog_active() then return end
    if state.playback_failure_visible then return end
    if state.osc_disabled or state.live_tv.list_open() then return end
    local mx = state.mouse_x
    local my = state.mouse_y

    if state.current_alpha < 0.1 then return end

    compute_layout()
    local L = state.layout

    -- Right-click on CC button: cycle subtitle backward
    if L.btn_cc and point_in_rect(mx, my, L.btn_cc) then
        -- The host maps only already-loaded, available rows to actual SIDs.
        -- Cycling is local, not a persisted menu selection or a sidecar fetch.
        mp.commandv("script-message", "silo-subtitle-cycle")
        return
    end
end

local function handle_mouse_up()
    state.drag_marker_edge(state.mouse_x)
    state.finish_marker_edge()
    local held = state.pressed_control
    state.pressed_control = nil
    request_tick()
    if state.native_menu_request or native_dialog_active() then return end
    if held == "btn_exit" or held == "btn_minimize" then
        consume_video_click()
        compute_layout()
        local button = state.layout[held]
        if hud_input_available() and button and point_in_rect(state.mouse_x, state.mouse_y, button) then
            mp.commandv("script-message", held == "btn_exit" and "silo-exit" or "silo-minimize")
        end
        return
    end

    if state.playback_failure_visible then
        state.dragging_seek = false
        state.dragging_volume = false
        return
    end
    if state.osc_disabled then return end
    if state.live_tv.on then return state.live_tv.mouse_up() end
    -- Complete seek drag
    if state.dragging_seek then
        state.dragging_seek = false
        state.live_tv.limit_drag()
        if state.duration > 0 then
            local target_time = state.seek_drag_pos * state.duration
            seek_and_resume(target_time, "absolute+keyframes")
        end
    end

    -- Complete volume drag
    if state.dragging_volume then
        state.dragging_volume = false
    end
end

local function handle_mouse_leave()
    state.pressed_control = nil
    request_tick()
    state.mouse_in_window = false
    state.mouse_in_bar = false
    if state.should_tick() and not state.dragging_seek and not state.dragging_volume then
        -- The open companion panel is part of the player: a pointer that moves onto it has not left.
        arm_osc_hide(state.companion and state.companion.open and config.hide_timeout or 0.5)
    end
end

local function handle_mouse_enter()
    if state.native_menu_request or native_dialog_active() then return end
    state.mouse_in_window = true
end

-- Scroll wheel for volume
local function handle_wheel_up()
    if state.native_menu_request or native_dialog_active() then return end
    if state.playback_failure_visible then return end
    if state.quality_menu_visible then return render_quality_menu(-1) end
    if state.stats_visible and state.stats_panel_rect and
        point_in_rect(state.mouse_x, state.mouse_y, state.stats_panel_rect) then
        state.stats_scroll_offset = math.max(0,
            (state.stats_scroll_offset or 0) - math.max(20, math.floor(40 * ui_scale())))
        render_stats()
        return
    end
    if state.subtitle_menu_visible then
        state.subtitle_menu_offset = math.max(1, state.subtitle_menu_offset - 1)
        render_subtitle_menu()
        return
    end
    if state.chapter_menu_visible then
        state.chapter_menu_offset = math.max(1, state.chapter_menu_offset - 1)
        render_chapter_menu()
        return
    end
    if state.audio_menu_visible then
        state.audio_menu_offset = math.max(1, state.audio_menu_offset - 1)
        render_audio_menu()
        return
    end
    local new_vol = math.min((state.volume or 100) + 5, 100)
    mp.commandv("set", "volume", tostring(new_vol))
    mp.osd_message(TF("web.player.volume.valueText", { percent = tostring(new_vol) }), 1)
    mp.commandv("script-message", "silo-volume-changed", tostring(new_vol))
    show_osc()
end

local function handle_wheel_down()
    if state.native_menu_request or native_dialog_active() then return end
    if state.playback_failure_visible then return end
    if state.quality_menu_visible then return render_quality_menu(1) end
    if state.stats_visible and state.stats_panel_rect and
        point_in_rect(state.mouse_x, state.mouse_y, state.stats_panel_rect) then
        state.stats_scroll_offset = math.min(state.stats_scroll_max or 0,
            (state.stats_scroll_offset or 0) + math.max(20, math.floor(40 * ui_scale())))
        render_stats()
        return
    end
    if state.subtitle_menu_visible then
        state.subtitle_menu_offset = state.subtitle_menu_offset + 1
        render_subtitle_menu()
        return
    end
    if state.chapter_menu_visible then
        state.chapter_menu_offset = state.chapter_menu_offset + 1
        render_chapter_menu()
        return
    end
    if state.audio_menu_visible then
        state.audio_menu_offset = state.audio_menu_offset + 1
        render_audio_menu()
        return
    end
    local new_vol = math.max((state.volume or 100) - 5, 0)
    mp.commandv("set", "volume", tostring(new_vol))
    mp.osd_message(TF("web.player.volume.valueText", { percent = tostring(new_vol) }), 1)
    mp.commandv("script-message", "silo-volume-changed", tostring(new_vol))
    show_osc()
end

-- Double-click for fullscreen
local function handle_mbtn_left_dbl()
    if state.native_menu_request or native_dialog_active() then return end
    if state.playback_failure_visible then return end
    mp.commandv("script-message", "silo-fullscreen-toggle")
end

--------------------------------------------------------------------------------
-- Property Observers
--------------------------------------------------------------------------------

local function remember_subtitle(index)
    state.last_subtitle = index
    state.last_subtitle_track = nil
    for _, track in ipairs(state.subtitle_tracks) do
        if track.index == index then state.last_subtitle_track = track; break end
    end
end

local function same_subtitle_identity(previous, track)
    if type(previous.track_id) == "string" and previous.track_id ~= "" then
        return previous.track_id == track.track_id
    end
    if type(track.track_id) == "string" and track.track_id ~= "" then return false end
    if type(previous.sync_key) == "string" and previous.sync_key ~= "" then
        return previous.sync_key == track.sync_key
    end
    if type(track.sync_key) == "string" and track.sync_key ~= "" then return false end
    -- Older inventories have no stable ID. Retain only an unchanged legacy
    -- row, never an ordinal now owned by different metadata.
    return previous.index == track.index and previous.language == track.language
        and previous.source == track.source and previous.codec == track.codec
        and previous.label == track.label and previous.forced == track.forced
        and previous.hearing_impaired == track.hearing_impaired
end

local function remembered_subtitle(tracks)
    local previous = state.last_subtitle_track
    if not previous then return nil end
    local match = nil
    for _, track in ipairs(tracks) do
        if same_subtitle_identity(previous, track) then
            if match then return nil end -- Ambiguous identity is not a route.
            match = track
        end
    end
    return match and not match.unplayable and match or nil
end

local function observe_properties()
    mp.observe_property("time-pos", "number", function(_, val)
        -- The zero fallback for a missing raw position isn't a landing at
        -- the replacement transport's offset, even if its spinner retires.
        if state.transport_reloading or state.marker_prompts.awaiting_position then
            state.marker_prompts.awaiting_position = val == nil
        end
        state.raw_time_pos = val or 0
        update_media_timeline()
        -- A credits seek can land after Next Up has covered the OSC and stopped its ticks.
        if val and state.post_roll_active and state.marker_prompts.pending then
            state.settle_marker_skip(state.time_pos, mp.get_time())
        end
    end)

    mp.observe_property("duration", "number", function(_, val)
        state.raw_duration = val or 0
        update_media_timeline()
    end)

    mp.observe_property("pause", "bool", function(_, val)
        state.pause = val or false
        show_osc()  -- Show OSC on any pause state change
        render_pause_indicator()
    end)

    mp.observe_property("volume", "number", function(_, val)
        state.volume = val or 100
    end)

    mp.observe_property("mute", "bool", function(_, val)
        state.mute = val or false
    end)

    -- Fullscreen state is managed by the host — listen for its updates
    mp.register_script_message("osc-fullscreen-state", function(val)
        local fullscreen = (val == "true")
        if state.fullscreen ~= fullscreen then
            state.fullscreen = fullscreen
            request_tick()
        end
    end)

    mp.register_script_message("osc-pip-state", function(val)
        local picture_in_picture = (val == "true")
        if state.picture_in_picture ~= picture_in_picture then
            state.picture_in_picture = picture_in_picture
            request_tick()
        end
    end)

    mp.register_script_message("osc-set-theme", function(rgb)
        local value = tostring(rgb or ""):gsub("#", "")
        if value:match("^[0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F]$") then
            -- Exact accentColor.ts accentOnDark/labelOn algorithm at 0b579aa6.
            local function luminance(r, g, b)
                local function c(v) v=v/255; return v <= 0.04045 and v/12.92 or ((v+0.055)/1.055)^2.4 end
                return 0.2126*c(r)+0.7152*c(g)+0.0722*c(b)
            end
            local function contrast(a,b) return (math.max(a,b)+0.05)/(math.min(a,b)+0.05) end
            local r,g,b = tonumber(value:sub(1,2),16),tonumber(value:sub(3,4),16),tonumber(value:sub(5,6),16)
            local panel,dark = luminance(16,16,19),luminance(20,20,23)
            for step=0,20 do
                local function mix(v) return math.floor(v+(255-v)*step/20+0.5) end
                local rr,gg,bb=mix(r),mix(g),mix(b)
                local light=luminance(rr,gg,bb)
                local label=contrast(light,1)>contrast(light,dark) and 1 or dark
                if contrast(light,panel)>=4.5 and contrast(light,label)>=4.5 then
                    config.accent_color=string.format("%02X%02X%02X",bb,gg,rr)
                    config.accent_foreground=label==1 and "FFFFFF" or "171414"
                    break
                end
            end
            request_tick()
        end
    end)

    mp.register_script_message("osc-subtitle-preferences", function(loaded, error_text, pending)
        state.subtitle_preferences_loaded = loaded == "true"
        state.subtitle_preferences_pending = pending == "true"
        if error_text and error_text ~= "" then mp.osd_message(error_text, 4) end
        render_subtitle_menu()
    end)
    mp.register_script_message("osc-set-subtitle-ai-mode", function(mode)
        state.subtitle_ai_mode = (mode == "translate" or mode == "generate") and mode or nil
        if state.subtitle_menu_visible then render_subtitle_menu() end
    end)
    mp.register_script_message("osc-set-report-available", function(val)
        state.report_available = (val == "true" or val == "1")
        request_tick()
    end)

    mp.register_script_message("osc-native-subtitle-dialog-opening", function(token, sequence)
        local request = state.native_menu_request
        if request and request.kind == 'subtitle' and request.owner == token and request.sequence == tonumber(sequence) then
            state.native_subtitle_dialog_request = {owner=token,sequence=request.sequence,focus_name=request.focus_name}
        end
    end)
    mp.register_script_message("osc-subtitle-dialog-closed", function(token, sequence, restore)
        if token then
            local request = state.native_subtitle_dialog_request
            if not request or request.owner ~= token or request.sequence ~= tonumber(sequence) then return end
            state.native_subtitle_dialog_request = nil
            if restore == 'true' and not state.osc_disabled and request.focus_name then
                state.controller_focus_name = request.focus_name; show_osc(); request_tick()
            end
            return
        end
        local restore_focus = state.restore_subtitle_focus_after_dialog
        state.restore_subtitle_focus_after_dialog = false
        if restore_focus then
            state.controller_focus_name = "btn_cc"
            show_osc()
            request_tick()
        end
    end)

    mp.register_script_message("osc-set-visibility", function(val)
        state.pressed_control = nil
        state.osc_disabled = (val == "false")
        if state.osc_disabled then
            local now = mp.get_time()
            state.settle_marker_skip(state.time_pos, now)
            state.pause_skip_offers(now)
            if state.tick_timer then state.tick_timer:stop() end
            if state.hide_timer then state.hide_timer:kill(); state.hide_timer = nil end
            trickplay.remove()
            trickplay.focus(-1)
            if state.live_tv.on or state.live_tv.program then state.live_tv.hide() end
            dismiss_transport_menus_for_fade()
            state.restore_subtitle_focus_after_dialog = false
            if state.osc_overlay then
                set_osc_overlay("", state.osc_overlay.res_x, state.osc_overlay.res_y)
            end
            if state.stats_overlay then
                state.stats_overlay.data = ""
                state.stats_overlay:update()
            end
            if state.subtitle_menu_overlay then
                state.subtitle_menu_overlay.data = ""
                state.subtitle_menu_overlay:update()
            end
            if state.quality_menu_overlay then
                state.quality_menu_overlay.data = ""
                state.quality_menu_overlay:update()
            end
            if state.audio_menu_overlay then
                state.audio_menu_overlay.data = ""
                state.audio_menu_overlay:update()
            end
            if state.chapter_menu_overlay then
                state.chapter_menu_overlay.data = ""
                state.chapter_menu_overlay:update()
            end
            -- Hide Playback Info through its renderer so the host is told the
            -- panel closed and its More menu stops reporting it as shown.
            state.stats_visible = false
            render_stats()
            state.subtitle_menu_visible = false
            state.quality_menu_visible = false
            state.audio_menu_visible = false
            state.chapter_menu_visible = false
        else
            -- The host intentionally disables OSC while its Playing Next
            -- surface owns input, but reuses this Lua VM and mpv instance for
            -- the successor episode. Treat re-enable as a fresh interactive
            -- surface: stale drag/hover/menu state from the outgoing episode
            -- must not keep the controls hidden or leave an invisible hit
            -- target behind. The next real mouse move will repopulate hover
            -- state; show_osc gives mouse, keyboard, and controller users an
            -- immediate visible control surface after the content swap.
            state.dragging_seek = false
            state.dragging_volume = false
            state.mouse_in_bar = false
            dismiss_transport_menus_for_fade()
            show_osc()
        end
        -- Standalone overlays do not share osc_overlay, so explicitly
        -- refresh them on both detach and return. Their renderers suppress
        -- output while osc_disabled without destroying lifecycle state.
        render_notice()
        render_buffering_quality()
        render_skip_button()
        state.render_companion_chip()
        render_next_episode_button()
        render_next_episode_countdown()
        render_translation_buffering()
        render_playback_wait()
        render_pause_indicator()
        render_playback_failure()
        request_tick()
    end)

    mp.register_script_message("osc-set-auto-play-next", function(value, play_generation, load_generation, show_prompt)
        if play_generation and (tonumber(play_generation) ~= (tonumber(state.marker_play_generation) or 0) or
            tonumber(load_generation) ~= (tonumber(state.marker_load_generation) or 0)) then return end
        state.auto_play_next = nil
        -- Off hides the floating offer. Manual navigation in the transport bar stays available.
        state.next_up_hidden = show_prompt == "false"
        if state.next_up_hidden and state.next_ep_visible then check_next_episode_button() end
        if value == "true" or value == "1" then state.auto_play_next = true
        elseif value == "false" or value == "0" then state.auto_play_next = false end
        render_next_episode_countdown()
    end)

    mp.register_script_message("osc-set-autoplay-gate", function(value)
        state.autoplay_gated = (value == "true" or value == "1")
        if state.autoplay_gated and state.next_ep_countdown_active then
            state.next_ep_countdown_active = false
            render_next_episode_countdown()
        end
        request_tick()
    end)

    mp.register_script_message("osc-set-end-time-format", function(clock, template, pad_hour)
        state.end_time_clock = clock == "24h" and "24h" or "12h"
        state.end_time_pad_hour = pad_hour ~= "false"
        if template and template:find("{time}", 1, true) then state.end_time_template = template end
        request_tick()
    end)

    mp.register_script_message("osc-set-text-weight", function(value)
        local strong = value == "strong"
        if state.strong_text == strong then return end
        state.strong_text = strong
        if state.stats_visible then render_stats() end
        if state.subtitle_menu_visible then render_subtitle_menu() end
        if state.quality_menu_visible then render_quality_menu() end
        if state.audio_menu_visible then render_audio_menu() end
        if state.chapter_menu_visible then render_chapter_menu() end
        if state.notice_visible then render_notice() end
        if state.subtitle_sync_notice then render_subtitle_sync_notice() end
        if state.skip_visible then render_skip_button() end
        if state.next_ep_visible then render_next_episode_button() end
        if state.next_ep_countdown_active then render_next_episode_countdown() end
        if state.translation_buffering then render_translation_buffering() end
        if state.playback_failure_visible then render_playback_failure() end
        if state.playback_loading or state.playback_buffering or state.transport_reloading then render_playback_wait() end
        state.buffering_quality_render_key = nil
        request_tick()
    end)

    mp.register_script_message("osc-set-title", function(title, subtitle)
        state.content_title = title or ""
        state.content_subtitle = subtitle or ""
    end)

    mp.register_script_message("osc-set-markers", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if ok and data then
            local incoming_content_id = tostring(data.content_id or "")
            local content_changed = state.marker_content_id ~= incoming_content_id
            local owner_changed = content_changed
                or state.marker_file_id ~= tonumber(data.file_id)
                or state.marker_load_generation ~= tonumber(data.load_generation)
                or state.marker_play_generation ~= tonumber(data.play_generation)
            if owner_changed then state.auto_play_next = nil; state.next_up_hidden = false end
            local reset_prompts = content_changed or state.marker_file_id ~= tonumber(data.file_id) or data.reset_auto_skip == true
            local changed = reset_prompts
            -- check_skip_markers projects the singular state ranges onto the
            -- active segment. Compare payloads, not that mutable projection.
            local previous_ranges, incoming_ranges = state.marker_payload_ranges or {}, {}
            -- A preview can start at zero, so a missing start must not be
            -- filled in when only an end was supplied.
            local complete_preview = tonumber(data.preview_start) ~= nil and tonumber(data.preview_end) ~= nil
            for _, kind in ipairs({"intro", "recap", "credits", "preview"}) do
                for _, edge in ipairs({"_start", "_end"}) do
                    local key = kind .. edge
                    incoming_ranges[key] = tonumber(data[key]) or 0
                    if kind == "preview" and not complete_preview then incoming_ranges[key] = 0 end
                    if (previous_ranges[key] or 0) ~= incoming_ranges[key] then changed = true end
                end
            end
            state.marker_payload_ranges = incoming_ranges
            local before, after = state.marker_segments or {}, type(data.marker_segments) == "table" and data.marker_segments or {}
            if #before ~= #after then changed = true end
            for index, segment in ipairs(after) do
                local old = before[index]
                if not old or old.kind ~= segment.kind or old.start_seconds ~= segment.start_seconds
                    or old.end_seconds ~= segment.end_seconds then changed = true end
            end
            if changed then
                local prompts = state.marker_prompts
                -- Keep only actions owned by a surviving range. Structured
                -- segments take precedence over the singular fallback per kind.
                local live = {}
                if not reset_prompts and (not prompts.pending or prompts.pending.prompt) then
                    for _, kind in ipairs({"intro", "recap", "credits", "preview"}) do
                        local represented = false
                        for _, segment in ipairs(after) do
                            if segment.kind == kind then
                                local a, b = tonumber(segment.start_seconds), tonumber(segment.end_seconds)
                                if state.valid_marker_range(a, b) then
                                    represented = true
                                    live[state.marker_key(kind, a, b)] = true
                                end
                            end
                        end
                        if not represented then
                            local a, b = incoming_ranges[kind .. "_start"], incoming_ranges[kind .. "_end"]
                            if state.valid_marker_range(a, b) then live[state.marker_key(kind, a, b)] = true end
                        end
                    end
                end
                for kind, offer in pairs(prompts.offers) do
                    if not live[offer.key] then prompts.offers[kind] = nil end
                end
                if prompts.pending and not live[prompts.pending.prompt and prompts.pending.prompt.key] then prompts.pending = nil end
                if prompts.undo and not live[prompts.undo.key] then prompts.undo = nil end
                if state.skip_offer and not live[state.skip_offer.key] then state.show_skip_offer(nil) end
            end
            if owner_changed then state.marker_details = {}; state.marker_details_generation = -1 end
            local reset_auto_skip = data.reset_auto_skip == true
                or content_changed
            state.marker_content_id = incoming_content_id
            state.marker_file_id = tonumber(data.file_id)
            state.marker_load_generation = tonumber(data.load_generation)
            state.marker_play_generation = tonumber(data.play_generation)
            state.marker_segments = type(data.marker_segments) == "table" and data.marker_segments or nil
            state.intro_start = tonumber(data.intro_start) or 0
            state.intro_end = tonumber(data.intro_end) or 0
            state.recap_start = tonumber(data.recap_start) or 0
            state.recap_end = tonumber(data.recap_end) or 0
            state.credits_start = tonumber(data.credits_start) or 0
            state.credits_end = tonumber(data.credits_end) or 0
            state.preview_start = incoming_ranges.preview_start
            state.preview_end = incoming_ranges.preview_end
            if reset_auto_skip then
                state.marker_prompts.resolved = {}
                state.marker_prompts.attempted = {}
            end
        end
    end)

    -- Cosmetic metadata has its own message. Never reset marker countdown,
    -- pending seek or undo ownership when only a display preference changes.
    mp.register_script_message("osc-set-marker-details", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if not ok or type(data) ~= "table" then return end
        if state.marker_load_generation ~= nil then
            local generation = tonumber(data.preference_generation)
            if tostring(data.content_id or "") ~= state.marker_content_id
                or tonumber(data.file_id) ~= state.marker_file_id
                or tonumber(data.load_generation) ~= state.marker_load_generation
                or not generation or generation < (state.marker_details_generation or -1) then return end
            state.marker_details_generation = generation
        end
        state.marker_details = {}
        for _, kind in ipairs({"intro", "recap", "credits", "preview"}) do
            if type(data[kind]) == "string" then state.marker_details[kind] = data[kind] end
        end
        render_skip_button()
    end)

    mp.register_script_message("osc-hold-marker-line", function(file, jump, replay)
        state.marker_hold = { file = tonumber(file), jump = tonumber(jump), replay = tonumber(replay) }
    end)

    -- { opening, serial, kind, labels = { start, finish }, ranges = { intro = { start, finish }, ... } } while
    -- the markers are edited; "null" when they are not, or when the editor's panel is not on the video.
    mp.register_script_message("osc-set-marker-edit", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str or "null")
        state.set_marker_edit(ok and type(data) == "table" and data or nil)
    end)

    -- { button, open, scale, chip = { full, compact } of { before, sub, after }, back }. The host owns
    -- every state; "null" takes all of it away.
    mp.register_script_message("osc-set-companion", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str or "null")
        local companion = ok and type(data) == "table" and data or nil
        local key = companion and json_str or ""
        if key == state.companion_key then return end
        state.companion, state.companion_key = companion, key
        compute_layout()
        local focus = state.controller_focus_name
        if (focus == "btn_companion" or focus == "btn_chip" or focus == "btn_back" or focus == "btn_back_x")
            and not state.layout[focus] then state.controller_focus_name = nil end
        state.render_companion_chip()
        if state.skip_visible then render_skip_button() end
        request_tick()
    end)
    -- The pointer moves on the panel: the controls stay up as they do for a move on the video.
    mp.register_script_message("osc-companion-activity", function()
        if state.companion and state.companion.open then show_osc() end
    end)
    -- The panel was closed from the keyboard: the focus goes back to its button.
    mp.register_script_message("osc-companion-focus", function()
        if state.osc_disabled or not (state.companion and state.companion.button) then return end
        state.controller_focus_name = "btn_companion"
        show_osc()
        request_tick()
    end)

    mp.register_script_message("osc-set-seek-intervals", function(back, forward)
        state.video_skip_back = tonumber(back) or 10
        state.video_skip_forward = tonumber(forward) or 30
        request_tick()
    end)
    local function owns_marker_preferences(play_generation, load_generation)
        return not play_generation or (tonumber(play_generation) == (tonumber(state.marker_play_generation) or 0)
            and tonumber(load_generation) == (tonumber(state.marker_load_generation) or 0))
    end
    -- FILE_LOADED refreshes settings even on same-file transport changes.
    -- Suspend the intro clock without treating that refresh as a viewer edit.
    mp.register_script_message("osc-suspend-intro-mode", function()
        state.intro_mode_pending = true
        local prompts, now = state.marker_prompts, mp.get_time()
        if prompts.offers.intro then state.update_skip_clock(prompts.offers.intro, now, false, true) end
        if prompts.undo then state.update_skip_clock(prompts.undo, now, false, true) end
        if state.skip_offer and state.skip_offer.kind == "intro" then state.show_skip_offer(nil) end
    end)
    mp.register_script_message("osc-set-intro-mode", function(mode, play_generation, load_generation)
        if not owns_marker_preferences(play_generation, load_generation) then return end
        state.intro_mode_pending = false
        if mode ~= "always" and mode ~= "ask" and mode ~= "never" then mode = "ask" end
        -- Settings can arrive during a seek or undo. Preserve a same-mode
        -- refresh and retire the previous intro action and clock together.
        if state.intro_mode == mode then request_tick(); return end
        state.intro_mode = mode
        local prompts = state.marker_prompts
        prompts.offers.intro, prompts.undo = nil, nil
        if prompts.pending and prompts.pending.prompt.kind == "intro" then prompts.pending = nil end
        if state.skip_offer and state.skip_offer.kind == "intro" then state.show_skip_offer(nil) end
        request_tick()
    end)
    mp.register_script_message("osc-set-auto-skip", function(intro, recap, credits, play_generation, load_generation)
        if not owns_marker_preferences(play_generation, load_generation) then return end
        state.auto_skip_intro = (intro == "true" or intro == "1")
        state.auto_skip_recap = (recap == "true" or recap == "1")
        state.auto_skip_credits = (credits == "true" or credits == "1")
        request_tick()
    end)

    -- Host tells us whether a next episode is queued. When "true", the
    -- Next Episode button becomes eligible to show in the last 5% of the
    -- current episode when playback is outside credits and preview ranges.
    mp.register_script_message("osc-set-next-episode", function(available)
        state.next_ep_available = (available == "true" or available == "1")
        if not state.next_ep_available and state.next_ep_visible then
            state.next_ep_visible = false
            render_next_episode_button()
        end
    end)

    mp.register_script_message("osc-show-notice", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if ok and data then
            show_notice(data.title, data.message, data.tone)
        end
    end)

    mp.register_script_message("osc-set-subtitle-sync", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if ok and data then state.subtitle_sync = data; render_subtitle_menu() end
    end)
    mp.register_script_message("osc-subtitle-sync-notice", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if not ok then return end
        -- Keep a cue reload's outcome readable while another watched track is busy.
        local current = state.subtitle_sync_notice
        if current and current.after_applying and data and data.tone == "progress" and not data.applying then
            state.subtitle_sync_pending = data
            return
        end
        state.subtitle_sync_pending = nil
        if state.subtitle_sync_timer then state.subtitle_sync_timer:kill(); state.subtitle_sync_timer = nil end
        state.subtitle_sync_notice = data
        render_subtitle_sync_notice()
        if data and data.title and data.tone ~= "progress" then
            data.after_applying = current and current.applying
            state.subtitle_sync_timer = mp.add_timeout(data.tone == "warning" and 9 or 6, function()
                state.subtitle_sync_timer = nil
                state.subtitle_sync_notice, state.subtitle_sync_pending = state.subtitle_sync_pending, nil
                render_subtitle_sync_notice()
            end)
        end
    end)

    mp.register_script_message("osc-show-playback-failure", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if not ok or not data then return end
        state.playback_failure_title = data.title or "Playback interrupted"
        state.playback_failure_message = data.message or "Playback could not continue."
        state.playback_failure_can_retry = data.can_retry ~= false
        -- Switching changes the setting and then retries, so it comes only with a retry.
        state.playback_failure_switch_automatic = data.switch_automatic == true and state.playback_failure_can_retry
        state.playback_failure_focus = state.playback_failure_action_names()[1]
        state.playback_failure_visible = true
        state.dragging_seek = false
        state.dragging_volume = false
        close_transport_menus(nil)
        render_playback_failure()
    end)

    -- Text-only refresh of a visible failure (interface language change); focus,
    -- actions and retry ability stay as they are.
    mp.register_script_message("osc-update-playback-failure", function(json_str)
        if not state.playback_failure_visible then return end
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if not ok or not data then return end
        if type(data.title) == "string" then state.playback_failure_title = data.title end
        if type(data.message) == "string" then state.playback_failure_message = data.message end
        render_playback_failure()
    end)

    mp.register_script_message("osc-clear-playback-failure", function()
        state.playback_failure_visible = false
        state.playback_failure_switch_automatic = false
        state.playback_failure_actions = {}
        render_playback_failure()
        show_osc()
    end)

    -- VideoPlayer.tsx explicitly cancels its credits countdown when the
    -- outer WatchPlaybackChrome enters post-roll. Keep that lifecycle split
    -- here too: the full post-roll screen owns autoplay after true EOF.
    mp.register_script_message("osc-set-post-roll", function(val)
        state.post_roll_active = (val == "true" or val == "1")
        if state.post_roll_active then
            local now = mp.get_time()
            state.settle_marker_skip(state.time_pos, now)
            state.pause_skip_offers(now)
            state.next_ep_countdown_cancelled = true
            state.next_ep_countdown_active = false
            state.next_ep_countdown_actions = {}
            render_next_episode_countdown()
        end
    end)

    mp.register_script_message("osc-set-loading", function(value)
        state.playback_loading = (value == "true" or value == "1")
        if state.playback_loading then
            trickplay.remove()
            trickplay.focus(-1)
            state.transport_reloading = false
            state.transport_reload_paused = nil
            state.playback_buffering = false
            state.playback_buffering_requested = false
            if state.playback_buffering_timer then
                state.playback_buffering_timer:kill()
                state.playback_buffering_timer = nil
            end
        end
        state.playback_spinner_frame = -1
        render_playback_wait()
        render_pause_indicator()
        request_tick()
    end)

    mp.register_script_message("osc-set-transport-reloading", function(value)
        state.transport_reloading = (value == "true" or value == "1")
        local now, pending = mp.get_time(), state.marker_prompts.pending
        if state.transport_reloading then
            if pending then pending.reload_at = pending.reload_at or now end
            state.pause_skip_offers(now)
            state.playback_loading = false
            state.playback_buffering = false
            state.playback_buffering_requested = false
            if state.playback_buffering_timer then
                state.playback_buffering_timer:kill()
                state.playback_buffering_timer = nil
            end
        else
            if pending and pending.reload_at then
                pending.at = pending.at + (now - pending.reload_at)
                pending.reload_at = nil
            end
            state.transport_reload_paused = nil
        end
        state.playback_spinner_frame = -1
        render_playback_wait()
        render_pause_indicator()
        request_tick()
    end)

    -- The load freeze pauses mpv itself. The host supplies the pause state the
    -- load restores, so the transport shows the viewer's choice meanwhile.
    mp.register_script_message("osc-set-transport-reload-pause", function(value)
        if not state.transport_reloading then return end
        state.transport_reload_paused = (value == "true" or value == "1")
        request_tick()
    end)

    -- The host composes the title backdrop for the current frame size; a
    -- clear names the key it retires so a late clear cannot drop a newer cover.
    mp.register_script_message("osc-set-loading-backdrop", function(key, file, width, height, stride, for_width, for_height, frame)
        local w, h, s = tonumber(width) or 0, tonumber(height) or 0, tonumber(stride) or 0
        if not key or key == "" or not file or file == "" or w <= 0 or h <= 0 or s < w * 4 then return end
        if not state.loading_backdrop or state.loading_backdrop.key ~= key then state.loading_backdrop_requested = nil end
        state.loading_backdrop = { key = key, file = file, w = w, h = h, stride = s,
            for_w = tonumber(for_width) or 0, for_h = tonumber(for_height) or 0, frame = tonumber(frame) or 0 }
        if state.playback_loading then render_playback_wait() end
    end)

    mp.register_script_message("osc-clear-loading-backdrop", function(key)
        if not state.loading_backdrop or state.loading_backdrop.key ~= key then return end
        state.loading_backdrop = nil
        state.loading_backdrop_requested = nil
        render_playback_wait()
    end)

    mp.register_script_message("osc-set-connection-outage", function(value)
        state.connection_outage = value == "true"
        if state.playback_buffering or state.playback_loading then render_playback_wait() end
    end)

    -- The interface language, refreshed in place: open menus, panels and
    -- prompts keep their state and only redraw their labels.
    mp.register_script_message("osc-set-locale", function(...)
        if not i18n.apply({...}) then return end
        render_osc()
        if state.stats_visible then render_stats() end
        if state.subtitle_menu_visible then render_subtitle_menu() end
        if state.quality_menu_visible then render_quality_menu() end
        if state.audio_menu_visible then render_audio_menu() end
        if state.chapter_menu_visible then render_chapter_menu() end
        if state.skip_visible then render_skip_button() end
        if state.next_ep_visible then render_next_episode_button() end
        if state.next_ep_countdown_active then render_next_episode_countdown() end
        if state.translation_buffering then render_translation_buffering() end
        if state.playback_failure_visible then render_playback_failure() end
        if state.playback_loading or state.playback_buffering or state.transport_reloading then render_playback_wait() end
        render_buffering_quality()
    end)

    mp.register_script_message("osc-set-hud-wait-labels", function(reconnecting, catching_up)
        state.reconnecting_label, state.catching_up_label = reconnecting, catching_up
        if state.playback_buffering or state.playback_loading then render_playback_wait() end
    end)

    mp.register_script_message("osc-set-buffering", function(value)
        local requested = (value == "true" or value == "1")
        state.playback_buffering_requested = requested
        if state.playback_buffering_timer then
            state.playback_buffering_timer:kill()
            state.playback_buffering_timer = nil
        end

        if requested then
            -- Mirror the desktop's former XAML debounce so tiny cache refills
            -- do not flash a spinner over otherwise smooth playback.
            state.playback_buffering_timer = mp.add_timeout(0.5, function()
                state.playback_buffering_timer = nil
                if state.playback_buffering_requested then
                    state.playback_buffering = true
                    state.playback_spinner_frame = -1
                    render_playback_wait()
                end
            end)
        else
            state.playback_buffering = false
            state.playback_spinner_frame = -1
            render_playback_wait()
        end
    end)

    mp.register_script_message("osc-set-next-episode-detail", function(json_str)
        remove_next_episode_still()
        state.next_ep_still, state.next_ep_still_requested = nil, nil
        state.next_ep_countdown_active = false
        state.next_ep_countdown_cancelled = false
        state.next_ep_countdown_started_at = 0
        state.next_ep_countdown_remaining = 10
        state.next_ep_countdown_actions = {}
        if not json_str or json_str == "" or json_str == "null" then
            state.next_ep_detail = nil
        else
            local ok, data = pcall(require("mp.utils").parse_json, json_str)
            state.next_ep_detail = ok and data or nil
        end
        render_next_episode_countdown()
    end)

    mp.register_script_message("osc-set-next-episode-still", function(key,file,width,height,stride)
        if not state.next_ep_detail or state.next_ep_detail.still_key ~= key then return end
        remove_next_episode_still()
        state.next_ep_still = file and file ~= "" and {key=key,file=file,w=tonumber(width),h=tonumber(height),stride=tonumber(stride)} or nil
        if not state.next_ep_still then state.next_ep_still_requested = nil end
        render_next_episode_countdown()
    end)

    mp.register_script_message("osc-update-next-episode-still-source", function(json_str)
        local ok, data = pcall(require('mp.utils').parse_json, json_str)
        if not ok or not data or not state.next_ep_detail then return end
        remove_next_episode_still()
        state.next_ep_still, state.next_ep_still_requested = nil, nil
        state.next_ep_detail.still_key, state.next_ep_detail.still_url = data.still_key, data.still_url
        render_next_episode_countdown()
    end)

    mp.register_script_message("osc-set-translation-buffering", function(json_str)
        if not json_str or json_str == "" or json_str == "null" or json_str == "false" then
            state.translation_buffering = false
            state.translation_buffering_label = "translated"
        else
            local ok, data = pcall(require("mp.utils").parse_json, json_str)
            state.translation_buffering = ok and data and data.active == true or false
            state.translation_buffering_label = ok and data and data.label or "translated"
        end
        state.translation_spinner_frame = -1
        render_translation_buffering()
        render_pause_indicator()
    end)

    mp.register_script_message("osc-room-quality-offer", function(label)
        state.room_quality_offer = label and label ~= "" and label or nil
        request_tick()
    end)

    mp.register_script_message("osc-room-seek-position", function(value)
        local position = tonumber(value)
        state.room_seek_position = position and position == position and math.abs(position) < math.huge
            and math.max(0, position) or nil
        request_tick()
    end)

    mp.register_script_message("osc-set-watch-party", function(json_str)
        if not json_str or json_str == "" or json_str == "null" then
            state.watch_party = nil
            state.room_seek_position = nil
            state.room_quality_offer = nil
            state.watch_party_actions = {}
            state.watch_party_end_confirm = false
        else
            local ok, data = pcall(require("mp.utils").parse_json, json_str)
            state.watch_party = ok and data or nil
        end
        request_tick()
    end)

    mp.register_script_message("osc-set-party-countdown", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str or "null")
        local countdown = ok and type(data) == "table" and data or nil
        if not countdown or not state.party_countdown or state.party_countdown.id ~= countdown.id then
            state.party_countdown_focus = nil
        end
        state.party_countdown = countdown
        state.party_countdown_actions = {}
        render_osc()
        render_playback_wait()
        request_tick()
    end)

    mp.register_script_message("osc-set-media-info", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if ok and data then
            state.media_info = data
        end
    end)

    -- play_method is display text; play_method_id is the raw wire method.
    mp.register_script_message("osc-set-stream-info", function(play_method, stream_type, protocol, video_codec, audio_codec, target_video_kbps, play_method_id)
        state.play_method_id = play_method_id ~= "" and play_method_id or nil
        state.play_method_str = play_method or ""
        state.stream_type_str = stream_type or ""
        state.protocol_str = protocol or ""
        state.stream_codec_video = video_codec or ""
        state.stream_codec_audio = audio_codec or ""
        state.stream_target_video_kbps = tonumber(target_video_kbps) or 0
    end)

    -- Direct connections: Direct, Direct (mapped port) or Regular; empty when they do not apply (no row).
    mp.register_script_message("osc-set-connection-path", function(label)
        local value = label or ""
        if state.connection_path_str == value then return end
        state.connection_path_str = value
        if state.stats_visible then render_stats() end
    end)

    mp.register_script_message("osc-set-subtitles", function(json_str, media_file_id)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if ok and data then
            local file_id = tonumber(media_file_id) or (data[1] and tonumber(data[1].media_file_id))
            if file_id ~= state.subtitle_menu_file_id then
                -- Combined indices and the caption shortcut's remembered row
                -- belong to one file, even when the new list reuses an index.
                state.last_subtitle = -1
                state.last_subtitle_track = nil
                state.active_subtitle = -1
                state.subtitle_ai_mode = nil
                state.subtitle_menu_visible = false
                state.subtitle_menu_items = {}
                if state.keyboard_menu_kind == "subtitles" then
                    state.keyboard_menu_kind = nil
                    state.keyboard_menu_index = 0
                end
            end
            -- The same file can reassign combined indices. Rebind the saved
            -- caption by identity before replacing the inventory it came from.
            local remembered = remembered_subtitle(data)
            if state.active_subtitle >= 0 then
                state.active_subtitle = remembered and remembered.index or -1
            end
            state.last_subtitle = remembered and remembered.index or -1
            state.last_subtitle_track = remembered
            state.subtitle_menu_file_id = file_id
            state.subtitle_tracks = data
            state.subtitle_menu_offset = 1
            -- Menus have their own overlay and hit targets; the base OSC tick
            -- cannot retire old rows or repaint a same-file inventory refresh.
            render_subtitle_menu()
            if state.subtitle_menu_visible and state.keyboard_menu_kind == "subtitles" then
                local count = #keyboard_menu_items("subtitles", state.subtitle_menu_items)
                local index = clamp(state.keyboard_menu_index, 1, math.max(1, count))
                if index ~= state.keyboard_menu_index then
                    state.keyboard_menu_index = index
                    render_subtitle_menu()
                end
            end
        end
    end)

    mp.register_script_message("osc-set-active-subtitle", function(idx)
        state.active_subtitle = tonumber(idx) or -1
        if state.active_subtitle >= 0 then
            remember_subtitle(state.active_subtitle)
        end
    end)

    mp.register_script_message("osc-set-audio-tracks", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if ok and data then
            state.audio_tracks = data
            state.audio_menu_offset = 1
            if #state.audio_tracks <= 1 then
                if state.controller_focus_name == "btn_audio" or state.controller_focus_name == "overflow_btn_audio" then
                    state.controller_focus_name = nil
                end
                if state.pressed_control == "btn_audio" then state.pressed_control = nil end
                state.audio_menu_visible = false
                render_audio_menu()
            end
        end
    end)

    mp.register_script_message("osc-set-episode-navigation", function(series_context, previous, following)
        state.series_context = (series_context == "true" or series_context == "1")
        state.prev_ep_available = (previous == "true" or previous == "1")
        state.next_ep_available = (following == "true" or following == "1")
    end)

    mp.register_script_message("osc-set-active-audio", function(idx)
        state.active_audio = tonumber(idx) or -1
    end)

    mp.register_script_message("osc-set-chapters", function(json_str)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if ok and data then
            remove_chapter_thumbnail_overlay()
            remove_chapter_thumbnail_menu_overlays()
            state.chapter_thumbnails = {}
            state.chapter_thumbnail_requested = {}
            state.chapters = data
            state.chapter_menu_offset = 1
            if #state.chapters == 0 then
                state.chapter_menu_visible = false
                render_chapter_menu()
            end
        end
    end)

    mp.register_script_message("osc-set-chapter-thumbnail", function(index, file, width, height, stride)
        local chapter_index = tonumber(index) or -1
        state.chapter_thumbnails[chapter_index] = {
            index = chapter_index,
            file = file,
            width = tonumber(width) or 0,
            height = tonumber(height) or 0,
            stride = tonumber(stride) or 0,
        }
        state.chapter_thumbnail_requested[chapter_index] = true
        -- The normal tick repaints only the base OSC. Chapter menus live in a
        -- separate ASS overlay, so a thumbnail that arrives while that menu is
        -- open must explicitly repaint it. Without this, every request and
        -- BGRA conversion succeeds but the menu keeps the placeholder it drew
        -- before the image was available; overlay-add is never issued until
        -- some unrelated input happens to rerender the menu.
        if state.chapter_menu_visible then
            render_chapter_menu()
        end
        request_tick()
    end)

    -- Chapter thumbnails may be generated after playback begins. Patch the
    -- URL in place when the server's chapter_thumbnail_ready event arrives;
    -- replacing the complete chapter list would discard every already-decoded
    -- BGRA preview and make the menu flash back to placeholders.
    mp.register_script_message("osc-patch-chapter-thumbnail-url", function(index, url)
        local chapter_index = tonumber(index) or -1
        if chapter_index < 0 or not url or url == "" then return end
        for _, chapter in ipairs(state.chapters or {}) do
            if tonumber(chapter.index) == chapter_index then
                chapter.thumbnail_url = url
                state.chapter_thumbnail_requested[chapter_index] = nil
                if state.chapter_menu_visible then
                    render_chapter_menu()
                else
                    render_osc()
                end
                return
            end
        end
    end)

    mp.register_script_message("osc-clear-chapter-thumbnail", function()
        remove_chapter_thumbnail_overlay()
        remove_chapter_thumbnail_menu_overlays()
        state.chapter_thumbnails = {}
        state.chapter_thumbnail_requested = {}
    end)

    -- Seek-bar previews of the played file: the grid and sheet count only (no
    -- URLs), or "" when the file has none. The same key with a fresh manifest
    -- keeps decoded sheets and lets failed ones be asked for again.
    mp.register_script_message("osc-set-seek-preview", function(json_str)
        local preview = nil
        if json_str and json_str ~= "" then
            local ok, data = pcall(require("mp.utils").parse_json, json_str)
            if ok and type(data) == "table" then
                local function positive(value) value = tonumber(value); return value and value > 0 and value or nil end
                preview = {
                    key = tostring(data.key or ""), interval_ms = positive(data.interval_ms),
                    width = positive(data.width), height = positive(data.height),
                    columns = positive(data.columns), rows = positive(data.rows),
                    count = positive(data.count), sheets = positive(data.sheets),
                }
                for _, field in ipairs({ "interval_ms", "width", "height", "columns", "rows", "count", "sheets" }) do
                    if not preview[field] then preview = nil; break end
                end
                if preview and preview.key == "" then preview = nil end
            end
        end
        local previous = state.seek_preview
        state.seek_preview = preview
        -- The host forgets which sheet was asked for whenever it reads the
        -- manifest; report the pointer's sheet again on the next frame.
        state.seek_preview_focus = nil
        if not (preview and previous and previous.key == preview.key) then
            trickplay.remove()
            state.seek_preview_sheets = {}
        end
        request_tick()
    end)

    mp.register_script_message("osc-set-seek-preview-sheet", function(key, index, status, file, tile_w, tile_h, stride)
        local preview = state.seek_preview
        local sheet = tonumber(index)
        if not preview or key ~= preview.key or not sheet then return end
        local w, h, s = tonumber(tile_w) or 0, tonumber(tile_h) or 0, tonumber(stride) or 0
        if status == "ready" and file and file ~= "" and w > 0 and h > 0 and s >= w * 4 then
            state.seek_preview_sheets[sheet] = { file = file, tile_w = w, tile_h = h, stride = s }
        else
            -- Evicted or failed: stop mapping the file so the host can delete it.
            local current = state.seek_preview_sheets[sheet]
            if current and current.file == state.seek_preview_overlay_file then trickplay.remove() end
            state.seek_preview_sheets[sheet] = nil
            -- An evicted sheet is asked for again when the pointer returns to it.
            if status == "evicted" and state.seek_preview_focus == sheet then state.seek_preview_focus = nil end
        end
        request_tick()
    end)

    mp.register_script_message("osc-set-quality-info", function(json_str, mode)
        local ok, data = pcall(require("mp.utils").parse_json, json_str)
        if not ok or not data then return end
        if mode == "labels" then
            -- A switch may be in flight. Keep the current inventory, order and selection.
            local labels = {}
            for _, ver in ipairs(data.versions or {}) do labels[ver.file_id] = ver.label end
            for _, ver in ipairs(state.quality_info and state.quality_info.versions or {}) do
                ver.label = labels[ver.file_id] or ver.label
            end
        else
            state.quality_info = data
            state.quality_switching = false
            if data.active_quality then
                state.active_quality = data.active_quality
            end
            if data.quality_preference then state.quality_preference = data.quality_preference end
        end
        if state.quality_menu_visible then render_quality_menu() end
    end)

    -- The second argument is the viewer's saved preference ("2160p"), which
    -- names the gear when the plan lights no menu entry.
    mp.register_script_message("osc-set-active-quality", function(tier_id, preference)
        state.active_quality = tier_id or "auto"
        if preference then state.quality_preference = preference end
        state.quality_switching = false
    end)

    mp.register_script_message("osc-pointer-mode", function(mode)
        state.touch_input = mode == "touch"
        compute_layout()
        render_pause_indicator()
        request_tick()
    end)
    -- The viewer's chosen speed; any other than 1 rides on the gear as a badge.
    mp.register_script_message("osc-set-playback-speed", function(rate)
        state.playback_speed = tonumber(rate) or 1
        request_tick()
    end)

    mp.observe_property("idle-active", "bool", function(_, val)
        state.idle = val ~= false
        if state.idle and not state.should_tick() then
            state.suspend_idle_osc()
        else
            request_tick()
        end
    end)

    mp.observe_property("media-title", "string", function(_, val)
        state.media_title = val or ""
    end)

    mp.observe_property("filename", "string", function(_, val)
        state.filename = val or ""
    end)

    mp.observe_property("video-params", "native", function(_, val)
        state.video_params = val
        if state.stats_visible then render_stats() end
    end)

    mp.observe_property("video-codec", "string", function(_, val)
        state.video_codec = val or ""
        if state.stats_visible then render_stats() end
    end)

    mp.observe_property("audio-codec-name", "string", function(_, val)
        state.audio_codec = val or ""
        if state.stats_visible then render_stats() end
    end)

    mp.observe_property("demuxer-cache-state", "native", function(_, val)
        state.demuxer_cache = val
    end)

    mp.observe_property("track-list", "native", function(_, val)
        state.track_list = val or {}
    end)

    mp.register_script_message("osc-buffering-quality", function(pill)
        state.buffering_quality_pill = pill and pill ~= "" and pill or nil
        state.buffering_quality_focus = 1
        render_buffering_quality()
    end)

    mp.observe_property("current-tracks/sub/id", "number", function(_, val)
        state.sub_track = val or 0
    end)

    mp.observe_property("osd-dimensions", "native", function(_, val)
        if val then
            if val.w and val.w > 0 then state.osd_width = val.w end
            if val.h and val.h > 0 then state.osd_height = val.h end
            compute_layout()
            render_pause_indicator()

            -- Every floating surface is positioned in OSD coordinates. mpv does
            -- not automatically reflow an existing ASS overlay when the host
            -- window changes size, so redraw every active surface immediately.
            -- Without this, fullscreen transitions leave controls and menus at
            -- coordinates calculated for the previous window size.
            if state.stats_visible then render_stats() end
            if state.subtitle_menu_visible then render_subtitle_menu() end
            if state.quality_menu_visible then render_quality_menu() end
            if state.audio_menu_visible then render_audio_menu() end
            if state.chapter_menu_visible then render_chapter_menu() end
            if state.notice_visible then render_notice() end
            render_buffering_quality()
            if state.subtitle_sync_notice then render_subtitle_sync_notice() end
            if state.skip_visible then render_skip_button() end
            if state.next_ep_visible then render_next_episode_button() end
            if state.next_ep_countdown_active then render_next_episode_countdown() end
            if state.translation_buffering then render_translation_buffering() end
            if state.playback_loading or state.playback_buffering or state.transport_reloading then render_playback_wait() end
            if state.playback_failure_visible then render_playback_failure() end
            request_tick()
        end
    end)
end

--------------------------------------------------------------------------------
-- Key Bindings
--------------------------------------------------------------------------------

local function setup_key_bindings()
    local function minimize_window()
        -- A live channel minimizes too: it goes on in the bar above the app's pages.
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() or state.live_tv.list_open() then return end
        mp.commandv("script-message", "silo-minimize")
    end
    mp.add_forced_key_binding("n", "silo-window-minimize", minimize_window)
    mp.add_forced_key_binding("N", "silo-window-minimize-shift", minimize_window)
    -- Mouse movement
    mp.add_key_binding("mouse_move", "silo-osc-mouse-move", handle_mouse_move)

    -- Mouse button down/up
    -- mbtn_left click handled via osc-mouse-down/osc-mouse-up script messages
    -- from the host app. Do NOT also bind mbtn_left here — it would double-fire
    -- handle_mouse_down and the drag would never release.

    -- Right-click (for CC subtitle cycle backward)
    mp.add_key_binding("mbtn_right", "silo-osc-mbtn-right", function()
        handle_mouse_move()  -- update position first
        handle_mouse_down_right()
    end)

    mp.add_key_binding("mbtn_left_dbl", "silo-osc-mbtn-left-dbl", function()
        -- Double-click toggles fullscreen only if NOT on the control bar
        if state.live_tv.on_panel(state.mouse_x, state.mouse_y) then return end
        if not state.mouse_in_bar or state.current_alpha < 0.1 then
            handle_mbtn_left_dbl()
        end
    end)

    -- We need to detect mouse-up to finish drags
    -- mpv doesn't have a direct mouse-up event, so we poll via key binding
    -- The approach: use mbtn_left with complex binding that detects release
    -- Actually, for libmpv embedded, the host sends discrete press/release events
    -- We handle release via the repeatable binding pattern

    -- For mouse release detection, we use a timer-based approach
    -- When dragging, check each tick if the button is still held
    -- This is handled in the tick function by checking mouse state

    -- Scroll wheel for volume
    mp.add_key_binding("wheel_up", "silo-osc-wheel-up", handle_wheel_up)
    mp.add_key_binding("wheel_down", "silo-osc-wheel-down", handle_wheel_down)

    -- Mouse leave/enter
    mp.add_key_binding("mouse_leave", "silo-osc-mouse-leave", handle_mouse_leave)
    mp.add_key_binding("mouse_enter", "silo-osc-mouse-enter", handle_mouse_enter)

    -- Stats toggle
    mp.add_key_binding("i", "silo-osc-toggle-stats", function()
        if not state.playback_failure_visible and not native_dialog_active() then toggle_stats() end
    end)
    mp.add_key_binding("I", "silo-osc-toggle-stats-shift", function()
        if not state.playback_failure_visible and not native_dialog_active() then toggle_stats() end
    end)

    -- Subtitle delay nudge routes through host-owned timing preferences rather
    -- than mpv's default action. Z slows subs (shows them later relative to
    -- audio); X speeds them up. Each press shifts by 100 ms; the
    -- OSD shows the current absolute delay so the user can dial it in.
    local function nudge_sub_delay(delta)
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() or state.live_tv.on then return end
        if not state.subtitle_preferences_loaded then return end
        set_subtitle_offset_ms(((mp.get_property_number("sub-delay") or 0) + delta) * 1000)
        local d = mp.get_property_number("sub-delay") or 0
        mp.osd_message(string.format("Subtitle delay: %+.0f ms", d * 1000), 1.5)
    end
    mp.add_key_binding("z", "silo-sub-delay-back", function() nudge_sub_delay(-0.1) end)
    mp.add_key_binding("x", "silo-sub-delay-fwd",  function() nudge_sub_delay( 0.1) end)

    -- Override F key — prevent mpv's default "cycle fullscreen" from firing
    -- Arrow keys: Left/Right = seek ±10s, Up/Down = volume ±5% (matching web player)
    mp.add_forced_key_binding("LEFT", "silo-seek-back", function()
        if native_menu_input("left") then return end
        if state.adjust_focused_volume("left") then return end
        if move_playback_failure_focus("previous") then return end
        if current_keyboard_menu() then return end
        seek_relative_and_resume(-state.video_skip_back)
    end)
    mp.add_forced_key_binding("RIGHT", "silo-seek-fwd", function()
        if native_menu_input("right") then return end
        if state.adjust_focused_volume("right") then return end
        if move_playback_failure_focus() then return end
        if current_keyboard_menu() then return end
        seek_relative_and_resume(state.video_skip_forward)
    end)
    mp.add_forced_key_binding("UP", "silo-vol-up", function()
        if native_menu_input("up") then return end
        if state.adjust_focused_volume("up") then return end
        if move_playback_failure_focus("previous") then return end
        if move_keyboard_menu_focus("previous") then return end
        if scroll_stats("up") then return end
        mp.commandv("add", "volume", "5")
    end)
    mp.add_forced_key_binding("DOWN", "silo-vol-down", function()
        if native_menu_input("down") then return end
        if state.adjust_focused_volume("down") then return end
        if move_playback_failure_focus() then return end
        if move_keyboard_menu_focus("next") then return end
        if scroll_stats("down") then return end
        mp.commandv("add", "volume", "-5")
    end)
    mp.add_forced_key_binding("HOME", "silo-menu-home", function()
        if state.live_tv.list_open() or native_menu_input("home") then return end
        if state.adjust_focused_volume("home") then return end
        if state.live_tv.on then return state.live_tv.earliest() end
        if state.playback_failure_visible then
            state.playback_failure_focus = state.playback_failure_action_names()[1]
            render_playback_failure()
            return
        end
        if not move_keyboard_menu_focus("home") and not scroll_stats("home") then
            state.controller_focus_name = "btn_skip_back"
            show_osc()
            request_tick()
        end
    end)
    mp.add_forced_key_binding("END", "silo-menu-end", function()
        if state.live_tv.list_open() or native_menu_input("end") then return end
        if state.adjust_focused_volume("end") then return end
        if state.live_tv.on then
            if not state.live_tv.cover.on then state.live_tv.activate("btn_live") end
            return
        end
        if state.live_tv.program and not state.playback_failure_visible and not current_keyboard_menu() then return state.live_tv.activate("btn_live") end
        if state.playback_failure_visible then
            state.playback_failure_focus = "exit"
            render_playback_failure()
            return
        end
        if not move_keyboard_menu_focus("end") and not scroll_stats("end") then
            state.controller_focus_name = "btn_fullscreen"
            show_osc()
            request_tick()
        end
    end)
    mp.add_forced_key_binding("ENTER", "silo-menu-activate", function()
        if native_menu_input("activate") then return end
        if state.playback_failure_visible then
            invoke_playback_failure_action(state.playback_failure_focus)
            return
        end
        if not activate_keyboard_menu_item() then
            activate_controller_focus()
        end
    end)
    mp.add_forced_key_binding("TAB", "silo-control-focus-next", function()
        if native_menu_input("down") then return end
        if move_playback_failure_focus() then return end
        move_controller_focus("right")
    end)
    mp.add_forced_key_binding("ESC", "silo-menu-escape", function()
        -- The list has the keys while it is open; one that comes here all the same closes it, not the player.
        if state.live_tv.list_open() then return mp.commandv("script-message", "silo-live-list", "close") end
        if not close_keyboard_surface() then
            local prompt = state.skip_visible and state.skip_offer
            if prompt then
                if state.skip_timed then
                    state.marker_prompts.resolved[prompt.key] = true
                    if prompt == state.marker_prompts.undo then state.marker_prompts.undo = nil end
                else
                    -- Desktop keeps Escape from leaving playback while an untimed pill is visible.
                    prompt.dismissed = true
                end
                state.show_skip_offer(nil)
                return
            end
            if buffering_quality_action("keep") then return end
            mp.commandv("script-message", "silo-escape-unhandled")
        end
    end)
    -- M = mute toggle
    mp.add_forced_key_binding("m", "silo-mute-toggle", function()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() then return end
        mp.commandv("cycle", "mute")
    end)
    mp.add_forced_key_binding("M", "silo-mute-toggle-shift", function()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() then return end
        mp.commandv("cycle", "mute")
    end)

    local function toggle_play_pause()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() then return end
        mp.commandv("script-message", "silo-pause-toggle")
    end
    mp.add_forced_key_binding("SPACE", "silo-play-pause-space", function()
        if not state.activate_timed_skip() then toggle_play_pause() end
    end)
    mp.add_forced_key_binding("k", "silo-play-pause-k", toggle_play_pause)
    mp.add_forced_key_binding("K", "silo-play-pause-k-shift", toggle_play_pause)

    local function toggle_captions()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() then return end
        if state.live_tv.on then return state.live_tv.captions.toggle() end
        if state.active_subtitle >= 0 then
            remember_subtitle(state.active_subtitle)
            state.active_subtitle = -1
            mp.commandv("script-message", "silo-subtitle-select", "-1")
        else
            local remembered = remembered_subtitle(state.subtitle_tracks)
            local target = remembered and remembered.index or -1
            if target < 0 then
                target = -1
                for _, track in ipairs(state.subtitle_tracks) do
                    if not track.unplayable then target = track.index or -1; break end
                end
            end
            if target >= 0 then
                remember_subtitle(target)
                state.active_subtitle = target
                mp.commandv("script-message", "silo-subtitle-select", tostring(target))
            end
        end
    end
    mp.add_forced_key_binding("c", "silo-captions-toggle", toggle_captions)
    mp.add_forced_key_binding("C", "silo-captions-toggle-shift", toggle_captions)

    -- Never let mpv's builtin j/J cycle an unverified or unavailable SID.
    -- Keep both directions local, using the same host-owned routes as CC.
    mp.add_forced_key_binding("j", "silo-subtitle-cycle-forward", function()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() or state.live_tv.on then return end
        mp.commandv("script-message", "silo-subtitle-cycle", "forward")
    end)
    mp.add_forced_key_binding("J", "silo-subtitle-cycle-backward", function()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() or state.live_tv.on then return end
        mp.commandv("script-message", "silo-subtitle-cycle")
    end)

    mp.add_forced_key_binding("f", "silo-fs-override", function()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() then return end
        mp.commandv("script-message", "silo-fullscreen-toggle")
    end)
    mp.add_forced_key_binding("F", "silo-fs-override-shift", function()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() then return end
        mp.commandv("script-message", "silo-fullscreen-toggle")
    end)
    mp.add_forced_key_binding("p", "silo-pip-override", function()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() then return end
        mp.commandv("script-message", "silo-pip-toggle")
    end)
    mp.add_forced_key_binding("P", "silo-pip-override-shift", function()
        if state.playback_failure_visible or state.native_menu_request or native_dialog_active() then return end
        mp.commandv("script-message", "silo-pip-toggle")
    end)
end

--------------------------------------------------------------------------------
-- Live channels
--
-- A live channel has the player to itself: its own head, bar, buttons, cover and
-- keys. Everything of it is in one table on the state, and the library's HUD
-- looks at state.live_tv.on where the two part ways. The host sends finished
-- text; nothing here formats a time or knows a rule of the channel.
-- A function of its own: the main chunk is close to LuaJIT's 200 locals.
--------------------------------------------------------------------------------
function state.define_live_tv()
    local live = {
        -- A scheduled channel's program: the library's HUD plays it, with the channel's head, card and way to live.
        program = nil, program_names = {},
        on = false, hud = {}, bar = { at_live = true }, cover = { on = false }, shown_cover = {}, stall = {}, tiles = {}, widths = {}, margins = {}, width_count = 0,
        cover_alpha = 0, picture_alpha = 0, stall_alpha = 0, last_draw = 0, names = {},
        overlay_ids = { head = 20, cover = 21, frame = 22 }, shown_bitmaps = {}, steps = 5, overhang = 4, taken = { right = 0, bottom = 0 },
    }
    state.live_tv = live
    local paper, ash, ink = config.text_color, config.dim_text_color, "110E0E"
    local utils = require("mp.utils")

    local function bgr(rgb)
        local r, g, b = tostring(rgb or ""):match("^(%x%x)(%x%x)(%x%x)$")
        return r and (b .. g .. r) or "2A2727"
    end

    local function rect(x, y, w, h)
        return { x = x, y = y, w = w, h = h, cx = x + w / 2, cy = y + h / 2 }
    end

    local function send(...) mp.commandv("script-message", ...) end

    local function measured(ass_text)
        if not live.meter then
            live.meter = mp.create_osd_overlay("ass-events")
            live.meter.hidden, live.meter.compute_bounds = true, true
        end
        live.meter.data, live.meter.res_x, live.meter.res_y = ass_text, state.osd_width, state.osd_height
        local ok, box = pcall(live.meter.update, live.meter)
        if ok and type(box) == "table" and tonumber(box.x0) and tonumber(box.x1) and box.x1 > box.x0 then return box.x1 - box.x0, box.x1 end
    end

    -- The box mpv draws a line in: the text, and a margin that depends on the font's size alone.
    local function drawn_width(text, size, bold, weight)
        local ass = assdraw.ass_new()
        draw_text(ass, 0, 0, ass_escape_text(text), size, "FFFFFF", "00", 1, 7, nil, bold, weight)
        local width = measured(ass.text)
        return width
    end

    -- How wide a line is drawn. mpv says so where it can; the estimate is for a player without a window.
    function live.measure(text, size, bold, weight)
        if text == "" then return 0 end
        local style = size .. "|" .. tostring(bold) .. "|" .. tostring(state.strong_text and weight) .. "|"
        local key = style .. text
        if live.widths[key] then return live.widths[key] end
        local margin = live.margins[style]
        if margin == nil then
            local once, twice = drawn_width("LIVE", size, bold, weight), drawn_width("LIVELIVE", size, bold, weight)
            margin = once and twice and clamp(2 * once - twice, 0, 12) or false
            live.margins[style] = margin
        end
        local drawn = margin and drawn_width(text, size, bold, weight)
        local width = drawn and math.max(1, drawn - margin) or i18n.units(text) * size * 0.56
        -- Live counters keep producing new strings even at a fixed resolution.
        if live.width_count >= 1024 then live.widths, live.width_count = {}, 0 end
        live.widths[key] = width
        live.width_count = live.width_count + 1
        return width
    end

    -- The start of a text that fits, with an ellipsis when it had to be cut.
    function live.fit(text, room, size, bold, weight)
        text = tostring(text or "")
        if text == "" or room <= size then return "" end
        if live.measure(text, size, bold, weight) <= room then return text end
        local chars = {}
        for char in text:gmatch("[%z\1-\127\194-\244][\128-\191]*") do chars[#chars + 1] = char end
        local low, high = 0, #chars
        while low < high do
            local middle = math.ceil((low + high) / 2)
            if live.measure(table.concat(chars, "", 1, middle) .. "…", size, bold, weight) <= room then low = middle
            else high = middle - 1 end
        end
        return low > 0 and (table.concat(chars, "", 1, low):gsub("%s+$", "") .. "…") or "…"
    end

    -- Lines no wider than the room. A word longer than a line, as in a script without spaces, is broken.
    function live.wrap(text, room, size, bold, weight)
        local lines, line = {}, ""
        for word in tostring(text or ""):gmatch("%S+") do
            local longer = line == "" and word or (line .. " " .. word)
            if live.measure(longer, size, bold, weight) <= room then line = longer
            else
                if line ~= "" then lines[#lines + 1] = line end
                line = word
                if live.measure(word, size, bold, weight) > room then
                    line = ""
                    for char in word:gmatch("[%z\1-\127\194-\244][\128-\191]*") do
                        if line ~= "" and live.measure(line .. char, size, bold, weight) > room then
                            lines[#lines + 1] = line
                            line = ""
                        end
                        line = line .. char
                    end
                end
            end
        end
        if line ~= "" then lines[#lines + 1] = line end
        return lines
    end

    ---------------------------------------------------------------- layout

    -- What the picture has of the window: all of it, or what the channel list leaves.
    local function room_of(W, H)
        if not live.browsing then return W, H end
        return math.max(1, math.floor(W * (1 - live.taken.right) + 0.5)), math.max(1, math.floor(H * (1 - live.taken.bottom) + 0.5))
    end

    -- The cover is one column. The channel keeps its place from the press to the picture: what is said
    -- under it changes, and the room of the program's lines is kept while they are not known.
    local function layout_cover(L, W, H, sc)
        local cover = live.cover.on and live.cover or live.shown_cover
        local roomy = W >= 640 * sc
        local c = { tile = math.floor((roomy and 96 or 80) * sc) }
        local title = tostring(cover.title or "")
        local names, programs = 32 * sc, 45.5 * sc
        local column = c.tile + 16 * sc + names + 16 * sc + programs + 24 * sc + 35 * sc
        local top = math.max(16 * sc, (32 * sc + H - column) / 2)
        local wrap_width, font = math.min(448 * sc, W - 48 * sc), math.floor(14 * sc)
        c.reason = live.wrap(cover.reason, wrap_width, font)
        c.lines = live.wrap(cover.detail, wrap_width, font)
        c.next = {}
        if tostring(cover.next_title or "") ~= "" then
            c.next = live.wrap((cover.next_label or "") .. "  " .. (cover.next_time or "") .. "  " .. cover.next_title, wrap_width, font)
        end
        local message = (cover.busy and 15 * sc or 0) + (title ~= "" and 28 * sc or 0)
            + (#c.reason > 0 and (8 + 22.75 * #c.reason) * sc or 0)
            + (#c.lines > 0 and (8 + 22.75 * #c.lines) * sc or 0)
            + (#c.next > 0 and (8 + 22.75 * #c.next) * sc or 0)
            + (tostring(cover.status or "") ~= "" and 28 * sc or 0)
            + (tostring(cover.retry or "") ~= "" and 68 * sc or 0)
        -- A refusal stands where the program's lines would, when there are none.
        local told = title ~= "" and tostring(live.hud.program or "") == ""
        local function message_top(from) return from + c.tile + 16 * sc + names + (told and 0 or 16 * sc + programs) + 24 * sc end
        local over = message_top(top) + message - (H - 20 * sc)
        if over > 0 then
            top = math.max(16 * sc, top - over)
            -- On a low window the tile's room is the message's.
            if title ~= "" and message_top(top) + message > H - 20 * sc then
                top = top - c.tile - 16 * sc
                c.hide_tile = true
            end
        end
        c.tile_x, c.tile_y = math.floor((W - c.tile) / 2), math.floor(top)
        c.name_y = top + c.tile + 16 * sc + names / 2
        c.program_y = c.name_y + names / 2 + 16 * sc
        c.message_y = message_top(top)
        live.column = c
        L.btn_live_retry = nil
        if live.cover.on and tostring(live.cover.retry or "") ~= "" then
            local w = 36 * sc + live.measure(live.cover.retry, math.floor(14 * sc), true, bolder_weight.emphasis)
            L.btn_live_retry = rect(math.floor((W - w) / 2), math.floor(c.message_y + message - 44 * sc), math.floor(w), math.floor(44 * sc))
        end
    end

    -- What both kinds of channel have: Exit and the channel's card at the top, and the way to live beside the bar.
    local function layout_top(L, W, sc)
        local hud, roomy, wide = live.hud, W >= 640 * sc, W >= 768 * sc
        local px = function(value) return math.floor(value * sc) end
        local label = px(14)

        -- Top: Exit on the left, the channel's card on the right.
        local top = px(roomy and 24 or 16)
        local exit_w = wide and math.max(px(84), px(60) + math.ceil(live.measure(T("web.player.exit"), label, true, bolder_weight.label))) or px(44)
        L.btn_exit = rect(px(roomy and 32 or 16), top, exit_w, px(44))
        L.btn_exit.label = wide and T("web.player.exit") or nil
        local card = { "btn_live_star", "btn_live_down", "btn_live_up" }
        if hud.guide then card[#card + 1] = "btn_live_guide" end
        if hud.channels then card[#card + 1] = "btn_live_list" end
        local labels = { btn_live_guide = hud.guide_text, btn_live_list = hud.channels_text }
        local gap, widths, total = px(roomy and 4 or 2), {}, px(4) * 2
        for index, name in ipairs(card) do
            local text = wide and labels[name] or nil
            widths[name] = text and (px(56) + math.ceil(live.measure(text, label, true, bolder_weight.label))) or px(44)
            total = total + widths[name] + (index > 1 and gap or 0)
        end
        L.live_card = rect(W - px(roomy and 32 or 12) - total, top, total, px(52))
        local x = L.live_card.x + px(4)
        for _, name in ipairs(card) do
            L[name] = rect(x, top + px(4), widths[name], px(44))
            L[name].label = wide and labels[name] or nil
            x = x + widths[name] + gap
        end
        return card
    end

    local function layout_pill(L, W, side, bar_y, sc)
        local hud, roomy = live.hud, W >= 640 * sc
        local px = function(value) return math.floor(value * sc) end
        local pill_font, pill_pad = px(11), px(roomy and 12 or 8)
        -- As wide as the longer of its two texts, whichever it says: the bar beside it is one length throughout.
        local pill_text = math.max(live.measure(tostring(hud.live_text or ""), pill_font, true, bolder_weight.badge),
            live.measure(tostring(hud.golive_text or ""), pill_font, true, bolder_weight.badge))
        local pill_w = pill_pad * 2 + px(14) + math.ceil(pill_text)
        local pill_target = math.max(px(44), pill_w)
        L.btn_live = rect(W - side - pill_target, bar_y - px(22), pill_target, px(44))
        L.btn_live.pill_w = pill_w
    end

    local function remeasure(W, H)
        if live.measured_for ~= W * 65536 + H then
            live.measured_for, live.widths, live.margins, live.width_count = W * 65536 + H, {}, {}, 0
        end
    end

    function live.layout()
        update_osd_dimensions()
        local W, H, sc = state.osd_width, state.osd_height, ui_scale()
        local hud, cover = live.hud, live.cover
        local RW, RH = room_of(W, H)
        local signature = table.concat({ W, H, RW, RH, tostring(live.browsing), tostring(hud.guide), tostring(hud.channels), tostring(hud.guide_text), tostring(hud.channels_text),
            tostring(hud.live_text), tostring(hud.golive_text), tostring(live.bar.seekable), #(hud.buttons or {}), tostring(hud.program ~= ""), tostring(cover.on), tostring(cover.busy), tostring(cover.title),
            tostring(cover.detail), tostring(cover.reason), tostring(cover.next_label), tostring(cover.next_time), tostring(cover.next_title),
            tostring(cover.status ~= ""), tostring(cover.retry), T("web.player.exit"), tostring(state.strong_text) }, "\0")
        signature = signature .. "\0" .. tostring((hud.info or "") ~= "") .. live.info_hole()
        if live.signature == signature and state.layout == live.rects then return end
        remeasure(W, H)
        live.signature = signature
        local L = { live = true }
        live.rects, state.layout = L, L
        local roomy = W >= 640 * sc
        local px = function(value) return math.floor(value * sc) end
        local card = layout_top(L, W, sc)
        -- Under the card, as the WebUI has it: playback information, for a session that plays.
        if live.info_offered() then L.btn_live_info = rect(W - px(roomy and 32 or 16) - px(44), px(80), px(44), px(44)) end

        -- Bottom, from the edge up: the buttons, the bar with the way to live at its end, the head.
        local side, row_y = px(roomy and 32 or 16), H - px(roomy and 32 or 12) - px(22)
        local bar_y = row_y - px(44)
        local gap = px(roomy and 6 or 4)
        L.btn_play = rect(side, row_y - px(22), px(44), px(44))
        L.btn_live_back = rect(L.btn_play.x + px(44) + gap, row_y - px(22), px(44), px(44))
        L.btn_live_forward = rect(L.btn_live_back.x + px(44) + gap, row_y - px(22), px(44), px(44))
        local right = W - side
        local function place(width)
            right = right - width
            local placed = rect(right, row_y - px(22), width, px(44))
            right = right - gap
            return placed
        end
        L.btn_fullscreen = place(px(44))
        live.extra_buttons = {}
        for index = #(hud.buttons or {}), 1, -1 do
            local name = "btn_live_extra_" .. index
            L[name] = place(px(44))
            table.insert(live.extra_buttons, 1, name)
        end
        if W >= 480 * sc then
            local width = px(W >= 1600 * sc and config.volume_bar_width or 72)
            right = right - width
            L.volume_bar = { x = right, y = row_y - px(config.volume_bar_height) / 2, w = width, h = px(config.volume_bar_height), cy = row_y }
            L.volume_inline = L.volume_bar
            L.volume_slider = state.volume_slider_rect(L.volume_bar)
            right = right - px(8)
        end
        L.btn_volume = place(px(44))
        layout_pill(L, W, side, bar_y, sc)
        -- How far behind live is said beside the pill, in room that is kept at live too.
        L.live_behind = live.bar.seekable and roomy and rect(L.btn_live.x - px(8 + 52), bar_y - px(22), px(52), px(44)) or nil
        L.live_bar = { x1 = side + px(6), x2 = (L.live_behind or L.btn_live).x - px(14), y = bar_y }
        L.live_head = { x = side + px(4), bottom = bar_y - px(38), right = W - side }
        L.bar_hit = { x = 0, y = bar_y - px(130), w = W, h = H - bar_y + px(130) }
        live.names = { "btn_live_retry" }
        for _, name in ipairs(card) do live.names[#live.names + 1] = name end
        live.names[#live.names + 1] = "btn_live_info"
        for _, name in ipairs({ "btn_play", "btn_live_back", "btn_live_forward", "btn_live", "btn_volume", "volume_slider" }) do live.names[#live.names + 1] = name end
        for _, name in ipairs(live.extra_buttons) do live.names[#live.names + 1] = name end
        live.names[#live.names + 1] = "btn_fullscreen"
        layout_cover(L, RW, RH, sc)

        -- The cover's bitmap leaves the buttons their own ground: it is made for where they are.
        local told = { RW, RH, string.format("%.4f", sc), live.head_tile(sc, roomy), live.column.tile }
        local holes = live.browsing and {} or { { L.btn_exit, L.btn_exit.h / 2 }, { L.live_card, 16 * sc } }
        if L.btn_live_retry then holes[#holes + 1] = { L.btn_live_retry, L.btn_live_retry.h / 2 } end
        if live.info_hole() ~= "" then holes[#holes + 1] = { state.stats_panel_rect, 16 * sc } end
        for _, hole in ipairs(holes) do
            for _, value in ipairs({ hole[1].x, hole[1].y, hole[1].w, hole[1].h, hole[2] }) do told[#told + 1] = string.format("%.1f", value) end
        end
        local layout = table.concat(told, " ")
        if live.told_layout ~= layout then
            live.told_layout = layout
            for index, value in ipairs(told) do told[index] = tostring(value) end
            send("silo-live-layout", unpack(told))
        end
    end

    function live.head_tile(sc, roomy) return math.floor((roomy and 48 or 40) * sc) end

    function live.head_lines(sc)
        local hud = live.hud
        return tostring(hud.program or "") ~= "" and (64.5 + (hud.next_room and 22 or 0)) * sc or 45.5 * sc
    end

    ---------------------------------------------------------------- what can be pressed

    -- The list belongs to the channel, even when its program uses the library's controls.
    function live.list_open() return live.browsing and (live.on or live.program ~= nil) end

    function live.enabled(name)
        local hud, covered = live.hud, live.cover.on == true
        if name == "btn_live_star" then return (hud.favorite or "") ~= "" end
        if name == "btn_live_up" then return hud.up == true end
        if name == "btn_live_down" then return hud.down == true end
        if name == "btn_live_retry" then return covered and (live.cover.retry or "") ~= "" end
        if name == "btn_exit" or name == "btn_live_guide" or name == "btn_live_list" then return true end
        if name == "btn_live_info" then return live.info_offered() end
        -- There is nothing to work before there is a picture.
        if covered then return false end
        if name == "btn_live" and live.program then return live.program.at_live ~= true end
        if name == "btn_live" then return live.bar.at_live ~= true or live.bar.can_go_closer == true end
        if name == "btn_live_back" then return live.bar.back == true end
        if name == "btn_live_forward" then return live.bar.forward == true end
        local extra = tostring(name):match("^btn_live_extra_(%d+)$")
        if extra then
            local button = (hud.buttons or {})[tonumber(extra)]
            return button ~= nil and button.enabled ~= false
        end
        return true
    end

    function live.hit(mx, my)
        local L = state.layout
        if live.browsing then return false end
        if L.live_card and point_in_rect(mx, my, L.live_card) then return true end
        if L.btn_exit and point_in_rect(mx, my, L.btn_exit) then return true end
        if L.btn_live_retry and point_in_rect(mx, my, L.btn_live_retry) then return true end
        if live.on_info(mx, my) then return true end
        if live.cover.on then return false end
        for _, name in ipairs(live.names) do
            local target = name == "volume_slider" and L.volume_slider or L[name]
            if target and point_in_rect(mx, my, target) then return true end
        end
        return L.live_bar ~= nil and my >= L.live_bar.y - 22 * ui_scale()
    end

    function live.focusable()
        local result = {}
        if live.browsing then return result end
        for _, name in ipairs(live.names) do
            local there = state.layout[name]
            if name == "volume_slider" then there = not live.cover.on and state.layout.volume_inline end
            if there and live.enabled(name) then result[#result + 1] = name end
        end
        return result
    end

    function live.activate(name)
        if name == "btn_live_star" then send("silo-live-favorite")
        elseif name == "btn_live_up" then send("silo-live-channel", "up")
        elseif name == "btn_live_down" then send("silo-live-channel", "down")
        elseif name == "btn_live_guide" then send("silo-live-guide")
        elseif name == "btn_live_list" then send("silo-live-list")
        elseif name == "btn_live" then send("silo-live-golive")
        elseif name == "btn_live_retry" then send("silo-live-retry")
        elseif name == "btn_live_info" then live.toggle_info()
        elseif name == "btn_live_back" then send("silo-live-skip", "back")
        elseif name == "btn_live_forward" then send("silo-live-skip", "forward")
        elseif name == "btn_play" then send("silo-pause-toggle")
        elseif name == "btn_volume" then mp.commandv("cycle", "mute")
        elseif name == "btn_fullscreen" then send("silo-fullscreen-toggle")
        else
            local extra = tostring(name):match("^btn_live_extra_(%d+)$")
            local button = extra and (live.hud.buttons or {})[tonumber(extra)]
            if button then send("silo-live-button", tostring(button.id)) end
        end
        show_osc()
        request_tick()
        return true
    end

    ---------------------------------------------------------------- the timeline

    -- The profile's skip, by its button or its arrow key. The host knows where there is nowhere to go.
    function live.skip(way)
        if live.cover.on or live.browsing or live.bar.seekable == false then return end
        send("silo-live-skip", way)
        show_osc()
    end

    function live.earliest()
        if live.cover.on or live.browsing or not live.bar.seekable then return end
        send("silo-live-seek", "earliest")
        show_osc()
    end

    -- Where on the bar a pointer is, in seconds behind live that can be reached. Close to live it is live.
    local function behind_at(mx)
        local bar, view = state.layout.live_bar, live.bar
        local share = clamp((mx - bar.x1) / math.max(1, bar.x2 - bar.x1), 0, 1)
        local behind = math.min(tonumber(view.available) or 0, (1 - share) * (tonumber(view.span) or 1))
        return behind <= 2 and 0 or behind
    end

    function live.on_bar(mx, my)
        local bar, reach = state.layout.live_bar, ui_scale()
        return live.bar.seekable == true and bar ~= nil and mx >= bar.x1 - 6 * reach and mx <= bar.x2 + 6 * reach
            and math.abs(my - bar.y) <= 22 * reach
    end

    function live.cancel_drag()
        state.first_slider = nil
        if state.dragging_seek then state.ignore_video_click_until = nil end
        state.dragging_seek, live.asked = false, nil
    end

    -- The picture moves once, where the drag ends. The thumb stays there until the host has answered.
    function live.mouse_up()
        state.dragging_volume = false
        if not state.dragging_seek then return end
        state.dragging_seek = false
        consume_video_click()
        if live.cover.on or not live.bar.seekable then return end
        compute_layout()
        local behind = behind_at(state.mouse_x)
        live.asked = { behind = behind, till = mp.get_time() + 0.5 }
        send("silo-live-seek", string.format("%.2f", behind))
        show_osc()
    end

    function live.mouse_down(mx, my)
        compute_layout()
        local L = state.layout
        if live.browsing or live.press_info(mx, my) then return end
        if state.current_alpha < 0.1 then return end
        if L.btn_exit and point_in_rect(mx, my, L.btn_exit) then
            -- Held until the same button's release, as in the library player.
            state.pressed_control = "btn_exit"
            consume_video_click()
            show_osc()
            return
        end
        local handled, slider = state.press_slider(mx, my)
        if handled then return slider end
        for _, name in ipairs(live.names) do
            if name ~= "volume_slider" and L[name] and point_in_rect(mx, my, L[name]) then
                consume_video_click()
                if live.enabled(name) then
                    state.pressed_control = name
                    live.activate(name)
                end
                return
            end
        end
    end

    -- A click on the picture plays and pauses. There is none under the cover.
    function live.video_click(mx, my)
        if live.cover.on or live.on_panel(mx, my) or (state.current_alpha > 0.1 and live.hit(mx, my)) then return end
        send("silo-pause-toggle")
    end

    ---------------------------------------------------------------- closed captions

    -- The captions inside the channel's picture (CEA-608). mpv decodes them and draws nothing; they are drawn here in
    -- the look the host has given mpv for subtitles. They come on a screen of 15 rows by 32 columns, and keep their
    -- order and where each row starts: one block, centered. mpv has a row as it is typed, not once it is whole, and a
    -- block that is centered anew with every word would slide about: one that goes on keeps its place.
    local captions = { on = false, rows = {}, shown = {}, lines = {}, starts = {} }
    live.captions = captions
    local caption_fonts = { Sans = "sans-serif", Serif = "serif", Monospace = "monospace" }
    -- What the decoder writes a row's place in: of a frame of 384 by 288, a tenth is left at each side.
    local caption_left, caption_column, caption_top, caption_row = 38.4, 9.6, 28.8, 15.36

    -- First start strictly after this point. Rewinding can fill holes in the timeline.
    local function after_start(starts, at)
        local low, high = 1, #starts + 1
        while low < high do
            local mid = math.floor((low + high) / 2)
            if starts[mid] <= at then low = mid + 1 else high = mid end
        end
        return low
    end

    local caption_lifetime = 16
    local function remember_start(start)
        local starts = captions.starts
        local index = after_start(starts, start)
        if starts[index - 1] == start then return end
        table.insert(starts, index, start)
        -- The displayed span excludes live delay and can grow without a reload.
        -- Keep every screen that could overlap media the relay still holds.
        -- Trim in batches, not on every letter typed at the live edge.
        local retained = tonumber(live.bar.retained_start)
        if not retained then return end
        local cutoff = math.min(start, retained) - caption_lifetime
        if starts[1] < cutoff - caption_lifetime then
            local kept = {}
            for i = after_start(starts, cutoff), #starts do kept[#kept + 1] = starts[i] end
            captions.starts = kept
        end
    end

    -- Each event is a whole screen. mpv can keep several open over a seek. Use the newest,
    -- but never leave a screen up for more than sixteen seconds of playback without an update.
    local function caption_screen(text, landing)
        local screen, newest, expires = "", captions.newest or -math.huge, nil
        -- A seek can land on either side of a replacement, even after it has ended.
        -- Keep start times only, never replay the text from before the seek.
        local at = landing
        if not at and (captions.next_change or not captions.newest) then at = mp.get_property_number("time-pos") end
        if at and (not captions.newest or (captions.next_change and at >= captions.next_change)) then
            local index = after_start(captions.starts, at)
            newest = math.max(newest, captions.starts[index - 1] or -math.huge)
            captions.next_change = captions.starts[index]
        end
        local before = newest
        for event in tostring(text or ""):gmatch("[^\r\n]+") do
            local times, body = event:match("^Dialogue: [^,]*,([^,]*,[^,]*)," .. ("[^,]*,"):rep(6) .. "(.*)$")
            local h, m, s, to_h, to_m, to_s = (times or ""):match("^(%d+):(%d+):([%d%.]+),(%d+):(%d+):([%d%.]+)$")
            if h then
                local from, to = h * 3600 + m * 60 + s, to_h * 3600 + to_m * 60 + to_s
                if from >= newest and (not landing or from <= landing + 0.5) then
                    screen, newest, expires = body, from, math.min(to, from + caption_lifetime)
                end
            end
        end
        -- A superseded event can remain open after its replacement ends.
        if newest > before then remember_start(newest) end
        if expires and captions.next_change and newest < captions.next_change then expires = math.min(expires, captions.next_change) end
        captions.newest = newest
        return screen, expires
    end

    local function caption_rows(text)
        local rows = {}
        for line in (text:gsub("\\N", "\n") .. "\n"):gmatch("(.-)\n") do
            local x, y = line:match("\\pos%(([%-%d%.]+),([%-%d%.]+)%)")
            line = line:gsub("\\{", "\1"):gsub("\\}", "\2"):gsub("{[^}]*}", ""):gsub("\1", "{"):gsub("\2", "}")
                :gsub("\\h", " "):gsub("\194\160", " "):gsub("%s+$", "")
            local lead = #line:match("^ *")
            if #line > lead then
                local last = rows[#rows]
                rows[#rows + 1] = {
                    row = y and math.floor((tonumber(y) - caption_top) / caption_row + 1.5) or last and last.row + 1 or 15,
                    column = (x and math.max(0, math.floor((tonumber(x) - caption_left) / caption_column + 0.5)) or 0) + lead,
                    text = line:sub(lead + 1),
                }
            end
        end
        table.sort(rows, function(a, b) return a.row < b.row end)
        return rows
    end

    -- From where a row starts to where its last letter ends.
    local function drawn_caption(text, look)
        local function at(part)
            local _, right = measured(string.format("{\\an7\\q2\\pos(0,0)\\bord0\\shad0\\fs%.1f\\fn%s}%s", look.size * part, look.font, ass_escape_text(text)))
            return right
        end
        local right = at(1)
        -- What is past the frame is not measured. A row that reaches its edge is, in half the size.
        if right and right >= state.osd_width - 8 then right = (at(0.5) or right / 2) * 2 end
        return right
    end

    local function caption_look(W, H, size)
        local function number(name, default) return tonumber(mp.get_property_number(name, default)) or default end
        local function color(name)
            local alpha, rgb = tostring(mp.get_property(name) or ""):match("^#(%x%x)(%x%x%x%x%x%x)$")
            return bgr(rgb or "FFFFFF"), string.format("%02X", 255 - tonumber(alpha or "FF", 16))
        end
        -- Of the largest frame of 16 by 9 that fits, as the WebUI's: a row fits a narrow window too.
        local scale, font = math.min(H, W * 9 / 16) / 720, mp.get_property("sub-font") or "Sans"
        local look = {
            size = math.max(8, math.floor(number("sub-font-size", 48) * scale + 0.5)), font = caption_fonts[font] or font,
            border = number("sub-border-size", 0) * scale, shadow = number("sub-shadow-offset", 0) * scale,
            top = mp.get_property("sub-align-y") == "top", margin = number("sub-margin-y", 22) * H / 720, scale = scale,
        }
        look.color, look.alpha = color("sub-color")
        look.edge, look.edge_alpha = color("sub-border-color")
        look.back, look.back_alpha = color("sub-back-color")
        look.box = look.shadow <= 0 and look.back_alpha ~= "FF"
        look.step = look.box and look.size * 1.2 + 5 * scale or look.size
        if size then
            local ratio = size / look.size
            look.size, look.step, look.scale = size, look.step * ratio, scale * ratio
            look.border, look.shadow = look.border * ratio, look.shadow * ratio
        end
        look.pad = math.max(look.box and 12 * look.scale or 0, look.border + look.shadow)
        look.room = math.max(1, W * 0.9 - 2 * look.pad)
        look.key = table.concat({ W, H, look.size, look.scale, look.font, look.border, look.shadow, tostring(look.top), look.margin,
            look.color, look.alpha, look.edge, look.edge_alpha, look.back, look.back_alpha }, "|")
        local before = captions.look
        if before and before.key == look.key then return before end
        -- As wide as a column is with capitals of this font, as far as 32 of them fit.
        local sample = "THE FERRY IS LATE AGAIN. HOW LATE IS IT?"
        local width = drawn_caption(sample, look)
        look.column = math.min(width and width / #sample or look.size * 0.5, look.room / 32)
        return look
    end

    local function caption_width(text, look)
        for _, line in ipairs(captions.look == look and captions.lines or {}) do
            if line.text == text then return line.width end
        end
        return drawn_caption(text, look) or i18n.units(text) * look.size * 0.56
    end

    -- A row that is wider than its room goes on under itself.
    local function caption_parts(text, look, room)
        if caption_width(text, look) <= room then return { text } end
        local parts, line = {}, ""
        for word in text:gmatch("%S+") do
            local longer = line == "" and word or line .. " " .. word
            if caption_width(longer, look) <= room then line = longer
            else
                if line ~= "" then parts[#parts + 1] = line end
                line = word
                if caption_width(word, look) > room then
                    line = ""
                    for char in word:gmatch("[%z\1-\127\194-\244][\128-\191]*") do
                        if line ~= "" and caption_width(line .. char, look) > room then
                            parts[#parts + 1], line = line, ""
                        end
                        line = line .. char
                    end
                end
            end
        end
        parts[#parts + 1] = line
        return parts
    end

    local function begins(text, with) return text:sub(1, #with) == with end

    local function arrange_captions(W, H, controls, size)
        local look, rows = caption_look(W, H, size), captions.rows
        local before = captions.look == look and captions.shown or {}
        local goes_on, letters, left, foot = false, 0, math.huge, 0
        -- A filling roll-up window moves every contiguous row up one, even if the last letters arrive with the roll.
        local filling = #rows == #before
        for i, row in ipairs(rows) do
            filling = filling and before[i].row == row.row + 1
                and (begins(row.text, before[i].text) or begins(before[i].text, row.text))
                and row.row == rows[1].row + i - 1
            letters, left, foot = letters + #row.text, math.min(left, row.column * look.column), math.max(foot, row.row)
            for _, old in ipairs(before) do
                -- Typed on, corrected, or moved up as a new row came in under it.
                goes_on = goes_on or (old.row >= row.row and old.row - row.row <= 2 and (begins(row.text, old.text) or begins(old.text, row.text)))
            end
        end
        local lines, right, slots, groups, group = {}, 0, 0, {}, nil
        for _, row in ipairs(rows) do
            -- Reserve a blank line even between independently anchored blocks.
            -- The grid supplies any extra distance unless the profile forces all rows to the top.
            if group and row.row > group.last + 1 then
                slots = slots + (look.top and row.row - group.last - 1 or 1)
            end
            if not group or (not look.top and row.row > group.last + 2) then
                group = { first = row.row, slot = slots }
                groups[#groups + 1] = group
            end
            local x = math.min(row.column * look.column, left + math.max(0, look.room - look.size * 1.2))
            for _, text in ipairs(caption_parts(row.text, look, look.room - (x - left))) do
                lines[#lines + 1] = { x = x, text = text, width = caption_width(text, look), row = row.row, slot = slots, group = group }
                slots = slots + 1
                right = math.max(right, x + lines[#lines].width)
            end
            group.last, group.after = row.row, slots
        end
        local origin
        if goes_on then origin = captions.origin
        elseif letters >= 10 and not captions.fresh then origin = (W - left - right) / 2
        -- The first letters of a row still being typed, or a screen come upon halfway, which may be: where the whole
        -- screen of 32 columns is in the middle.
        else origin = W / 2 - 16 * look.column end
        origin = clamp(origin, W * 0.05 + look.pad - left, W * 0.95 - look.pad - right)
        -- Reserve the incoming row during the roll. A full window keeps its first row.
        local below = goes_on and captions.foot - foot == 1
            and (captions.foot == 15 or filling or (before[1] and rows[1].row == before[1].row)) and 1 or 0
        slots = slots + below
        group.last, group.after = foot + below, slots
        -- Give up the picture inset before shrinking text in a shallow picture.
        -- Only the foot block and the gap before it can use space below the picture.
        local window_foot = not look.top and group.last >= 15
        local needed = slots * look.step
        local last_in_picture = groups[#groups - (window_foot and 1 or 0)]
        local in_picture = last_in_picture and last_in_picture.after * look.step or 0
        local inset = math.min(look.margin, math.max(0, (captions.picture_bottom - captions.picture_top - math.max(look.step, in_picture)) / 2))
        local top, picture_bottom = captions.picture_top + inset, captions.picture_bottom - inset
        local bottom = window_foot and H - look.margin or picture_bottom
        local pitch = math.max(0, (picture_bottom - top - look.step) / 14)
        -- Express each anchor relative to the packed slots. Nondecreasing offsets
        -- keep blocks apart even when the controls reduce the available height.
        local offset = top
        for _, block in ipairs(groups) do
            if not look.top then
                local above = math.max(0, block.first - 1)
                local preferred = top + above * pitch - block.slot * look.step
                if block.last >= 15 then
                    -- Roll-up rows rest at the window margin. A block spanning both anchors
                    -- shares spare space between authored rows, never between wrapped parts.
                    local at_foot = bottom - block.after * look.step
                    if block.first <= 5 then
                        block.extra = math.max(0, at_foot - math.max(offset, preferred)) / (block.last - block.first)
                    end
                    preferred = at_foot
                else
                    -- Keep every grid anchor where the block fits, then distribute the
                    -- remaining travel over the rows that would otherwise hit the bottom.
                    local travel = picture_bottom - top - (block.after - block.slot) * look.step
                    local fixed = pitch > 0 and math.max(0, math.min(above, math.floor(travel / pitch + 1e-6))) or 0
                    local fraction = (above - fixed) / (above - fixed + 15 - block.last)
                    local shift = fixed * pitch + fraction * (travel - fixed * pitch)
                    preferred = math.min(preferred, top + shift - block.slot * look.step, picture_bottom - in_picture)
                end
                offset = math.max(offset, preferred)
            end
            block.offset = offset
        end
        local resting = bottom
        local function position(line, limit)
            local block = line.group
            local anchor = block.offset - (block.last - line.row) * (block.extra or 0)
            return math.max(top, math.min(anchor, limit - needed)) + line.slot * look.step
        end
        if controls then
            if live.head_top then bottom = math.min(bottom, live.head_top - 16 * ui_scale()) end
            -- Leave short centered rows alone. Only the ends of the top strip carry controls.
            for _, button in ipairs({ state.layout.btn_exit, state.layout.live_card }) do
                for _, line in ipairs(lines) do
                    local x = origin + line.x
                    local y = position(line, bottom)
                    if y < button.y + button.h and x - look.pad < button.x + button.w and x + line.width + look.pad > button.x then
                        top = math.max(top, button.y + button.h + 4 * ui_scale())
                        break
                    end
                end
            end
        end
        -- Fit at the requested size when possible. Rewrap at the smaller size so continuations
        -- can share a row again rather than shrinking a screen full of unnecessary line breaks.
        local fit = (bottom - top) / needed
        if in_picture > 0 then fit = math.min(fit, (picture_bottom - top) / in_picture) end
        if fit < 1 - 1e-9 and look.size > 1 then
            local smaller = math.floor(look.size * math.max(fit, 0.75))
            return arrange_captions(W, H, controls, math.min(smaller, look.size - 1))
        end
        captions.fresh, captions.origin, captions.foot = false, origin, foot + below
        for _, line in ipairs(lines) do
            line.top = position(line, resting)
            line.lift = line.top - position(line, bottom)
        end
        captions.look, captions.shown, captions.lines = look, rows, lines
        captions.controls, captions.layout, captions.head_top = controls, state.layout, live.head_top
        captions.w, captions.h, captions.stale = W, H, false
    end

    local function hear_captions(_, text, landing)
        if not captions.on or captions.pending then return end
        local screen, expires = caption_screen(text, landing)
        captions.expires = expires
        local rows = caption_rows(screen)
        local said = {}
        for _, row in ipairs(rows) do said[#said + 1] = row.row .. "," .. row.column .. "," .. row.text end
        said = table.concat(said, "\n")
        if captions.said == said then return end
        captions.said, captions.rows, captions.stale = said, rows, true
        request_tick()
    end

    -- Said again when the look has changed.
    function captions.set(on)
        captions.stale = true
        if captions.on == on then return end
        captions.on, captions.fresh, captions.newest, captions.next_change = on, true, nil, nil
        if on then mp.observe_property("sub-text/ass-full", "string", hear_captions)
        else
            mp.unobserve_property(hear_captions)
            captions.rows, captions.shown, captions.said, captions.expires, captions.pending = {}, {}, nil, nil, nil
        end
        request_tick()
    end

    function captions.discontinuity()
        if not captions.on then return end
        hear_captions(nil, "")
        captions.pending, captions.fresh, captions.shown, captions.newest = true, true, {}, nil
        captions.next_change = nil
    end

    function captions.new_file()
        captions.discontinuity()
        captions.starts, captions.next_change = {}, nil
    end

    -- A cache refill also restarts playback. Only a seek or a new file needs a fresh decoder
    -- snapshot: the landing point can be in the middle of a still-open screen.
    function captions.restarted()
        if not captions.pending then return end
        captions.pending = nil
        hear_captions(nil, mp.get_property("sub-text/ass-full"), mp.get_property_number("time-pos"))
    end

    -- The host knows whether this channel has any.
    function captions.toggle()
        send("silo-live-button", "captions")
        show_osc()
    end

    ---------------------------------------------------------------- drawing

    local function overlay_of(name, z)
        if not live[name] then
            live[name] = mp.create_osd_overlay("ass-events")
            live[name].z = z
        end
        return live[name]
    end

    -- Each update is a command mpv redraws for: only what changed is sent.
    local function show_overlay(name, z, text)
        if not live[name] and text == "" then return end
        local overlay = overlay_of(name, z)
        if overlay.data == text and overlay.res_x == state.osd_width and overlay.res_y == state.osd_height then return end
        overlay.data, overlay.res_x, overlay.res_y = text, state.osd_width, state.osd_height
        overlay:update()
    end

    local function draw_captions(dt)
        if captions.expires and (mp.get_property_number("time-pos") or 0) >= captions.expires then hear_captions(nil, "") end
        if #captions.rows == 0 or captions.pending or live.cover_alpha >= 1 then
            captions.lift = nil
            show_overlay("captions_overlay", 30, "")
            return
        end
        local W, H = room_of(state.osd_width, state.osd_height)
        -- While the controls are up, captions at the foot stand clear of them, and come down once they have gone.
        local toward, lift = (state.target_alpha > 0 or state.current_alpha > 0) and not live.browsing and 1 or 0, captions.lift
        captions.lift = not lift and toward or lift < toward and math.min(toward, lift + dt / 0.2) or math.max(toward, lift - dt / 0.2)
        local controls = not live.browsing and (toward > 0 or captions.lift > 0)
        local dims = mp.get_property_native("osd-dimensions") or {}
        local picture_top = math.max(0, tonumber(dims.mt) or 0)
        local picture_bottom = math.min(H, state.osd_height - math.max(0, tonumber(dims.mb) or 0))
        if picture_bottom <= picture_top then picture_top, picture_bottom = 0, H end
        if captions.stale or captions.w ~= W or captions.h ~= H or captions.controls ~= controls
            or captions.layout ~= state.layout or captions.head_top ~= live.head_top
            or captions.picture_top ~= picture_top or captions.picture_bottom ~= picture_bottom then
            captions.picture_top, captions.picture_bottom = picture_top, picture_bottom
            arrange_captions(W, H, controls)
        end
        local look, eased = captions.look, captions.lift * captions.lift * (3 - 2 * captions.lift)
        local ass, beside = assdraw.ass_new(), look.pad
        for _, line in ipairs(captions.lines) do
            local x, top = captions.origin + line.x, line.top - line.lift * eased
            if look.box then draw_rounded_rect(ass, x - beside, top, x + line.width + beside, top + look.step - look.scale, 4 * look.scale, look.back, look.back_alpha, 1) end
            ass:new_event()
            ass:append(string.format("{\\an4\\q2\\pos(%.1f,%.1f)\\fs%d\\fn%s\\bord%.2f\\shad%.2f\\1c&H%s&\\1a&H%s&\\3c&H%s&\\3a&H%s&\\4c&H%s&\\4a&H%s&}%s",
                x, top + look.step / 2, look.size, look.font, look.border, look.shadow, look.color, look.alpha, look.edge, look.edge_alpha,
                look.back, look.box and "FF" or look.back_alpha, ass_escape_text(line.text)))
        end
        show_overlay("captions_overlay", 30, ass.text)
    end

    -- A bitmap of the host's, in one of its strengths. mpv draws bitmaps above every text.
    local function show_bitmap(kind, bitmap, x, y, w, h, strength)
        local step = bitmap and math.floor(clamp(strength, 0, 1) * bitmap.steps + 0.5) or 0
        if step <= 0 then
            if live.shown_bitmaps[kind] then
                pcall(mp.command_native, { name = "overlay-remove", id = live.overlay_ids[kind] })
                live.shown_bitmaps[kind] = nil
            end
            return
        end
        local signature = table.concat({ bitmap.file, bitmap.serial, step, x, y, w, h }, "|")
        if live.shown_bitmaps[kind] == signature then return end
        local ok = pcall(mp.command_native, {
            name = "overlay-add", id = live.overlay_ids[kind], x = x, y = y, file = bitmap.file,
            offset = (step - 1) * bitmap.stride * bitmap.h, fmt = "bgra", w = bitmap.w, h = bitmap.h, stride = bitmap.stride, dw = w, dh = h,
        })
        live.shown_bitmaps[kind] = ok and signature or nil
    end

    -- The tile stands with the channel's initials; its logo fades in over them, in the same place.
    local function draw_tile(ass, kind, x, y, size, font, alpha)
        local sc, hud, tile = ui_scale(), live.hud, live.tiles[kind]
        local radius = math.floor(size / 4)
        local arrived = tile and clamp((mp.get_time() - tile.since) / 0.2, 0, 1) or 0
        if hud.edge == "plain" then
            draw_rounded_rect(ass, x - 1, y - 1, x + size + 1, y + size + 1, radius + 1, "FFFFFF", "E1", alpha)
        elseif (hud.edge or "") ~= "" then
            draw_rounded_rect(ass, x - 1, y - 1, x + size + 1, y + size + 1, radius + 1, bgr(hud.edge), "59", alpha)
        end
        draw_rounded_rect(ass, x, y, x + size, y + size, radius, bgr(hud.tile), "00", alpha)
        if arrived < 1 and (hud.monogram or "") ~= "" then
            draw_text(ass, x + size / 2, y + size / 2, ass_escape_text(hud.monogram), math.floor(font * sc), "FFFFFF", "00", alpha, 5, nil, true, bolder_weight.badge)
        end
        -- mpv draws bitmaps above every text: under the playback information the logo has to go.
        local panel = state.stats_panel_rect
        local under = panel and x < panel.x + panel.w and x + size > panel.x and y < panel.y + panel.h and y + size > panel.y
        show_bitmap(kind, tile, x, y, size, size, under and 0 or alpha * arrived)
    end

    -- "5.1 Harbour One": the number in paper before a name in ash.
    local function channel_line(room, size, bold, name_color, number_color)
        local number, name = tostring(live.hud.number or ""), tostring(live.hud.name or "")
        local lead = number ~= "" and (number .. "  ") or ""
        name = live.fit(name, room - live.measure(lead, size, bold), size, bold)
        return (number ~= "" and ("{\\1c&H" .. number_color .. "&}" .. ass_escape_text(number) .. "  ") or "")
            .. "{\\1c&H" .. name_color .. "&}" .. ass_escape_text(name)
    end

    local function draw_cover(now)
        local cover, sc = live.shown_cover, ui_scale()
        local W, H = room_of(state.osd_width, state.osd_height)
        local alpha, c = live.cover_alpha, live.column
        if alpha <= 0 or not c then
            show_overlay("cover_overlay", 44, "")
            show_overlay("progress_overlay", 45, "")
            show_bitmap("cover")
            show_bitmap("frame")
            return
        end
        local ass = assdraw.ass_new()
        -- Under the copy of the last picture it is black. Until the copy is there, the frozen picture itself shows through.
        draw_rect(ass, 0, 0, W, H, "000000", live.scrim and "52" or "00", alpha)
        -- Past the frame on each side: a scaled bitmap is faint at its own edge. LiveCoverBitmap counts on it.
        show_bitmap("frame", live.frame, -live.overhang, -live.overhang, W + 2 * live.overhang, H + 2 * live.overhang, alpha)
        local room = W - 48 * sc
        if c.hide_tile then show_bitmap("cover")
        else draw_tile(ass, "cover", c.tile_x, c.tile_y, c.tile, W >= 640 * sc and 30 or 24, alpha) end
        local name_font = math.floor((W >= 640 * sc and 24 or 20) * sc)
        draw_text(ass, W / 2, c.name_y, channel_line(room, name_font, true, paper, ash), name_font, paper, "00", alpha, 5, nil, true, bolder_weight.label)
        local program = tostring(live.hud.program or "")
        if program ~= "" then
            local font = math.floor((W >= 640 * sc and 16 or 14) * sc)
            draw_text(ass, W / 2, c.program_y + 12 * sc, ass_escape_text(live.fit(program, room, font)), font, paper, "00", alpha, 5)
            draw_text(ass, W / 2, c.program_y + 35.5 * sc, ass_escape_text(live.fit(live.hud.times, room, math.floor(13 * sc))), math.floor(13 * sc), ash, "00", alpha, 5)
        end
        local y = c.message_y + (cover.busy and 15 * sc or 0)
        if tostring(cover.title or "") ~= "" then
            local font = math.floor(18 * sc)
            draw_text(ass, W / 2, y + 14 * sc, ass_escape_text(live.fit(cover.title, room, font, true, bolder_weight.label)), font, paper, "00", alpha, 5, nil, true, bolder_weight.label)
            y = y + 28 * sc
        end
        for _, lines in ipairs({ c.reason, c.lines, c.next }) do
            if #lines > 0 then
                y = y + 8 * sc
                for _, line in ipairs(lines) do
                    draw_text(ass, W / 2, y + 11 * sc, ass_escape_text(line), math.floor(14 * sc), ash, "00", alpha, 5)
                    y = y + 22.75 * sc
                end
            end
        end
        if tostring(cover.status or "") ~= "" then
            if y > c.message_y + 15 * sc then y = y + 8 * sc end
            draw_text(ass, W / 2, y + 10 * sc, ass_escape_text(live.fit(cover.status, room, math.floor(14 * sc))), math.floor(14 * sc), ash, "00", alpha, 5)
        end
        local retry = state.layout.btn_live_retry
        if retry then
            local touched = hud_interaction("btn_live_retry", retry)
            draw_rounded_rect(ass, retry.x, retry.y, retry.x + retry.w, retry.y + retry.h, retry.h / 2,
                (touched == "hover" or touched == "focused" or touched == "pressed") and "FFFFFF" or paper, "00", alpha)
            draw_text(ass, retry.cx, retry.cy, ass_escape_text(cover.retry), math.floor(14 * sc), ink, "00", alpha, 5, nil, true, bolder_weight.emphasis)
        end
        show_overlay("cover_overlay", 44, ass.text)

        -- A light gliding along a line, once the wait has lasted a moment. Its room is always kept.
        local progress = ""
        if cover.busy and live.busy_since and now - live.busy_since >= 0.3 then
            local shown = clamp((now - live.busy_since - 0.3) / 0.4, 0, 1) * alpha
            local x, w, h = W / 2 - 60 * sc, 120 * sc, math.max(2, math.floor(3 * sc))
            local top = math.floor(c.message_y)
            ass = assdraw.ass_new()
            draw_rounded_rect(ass, x, top, x + w, top + h, h / 2, "FFFFFF", "D6", shown)
            local eased = 1 - (1 - ((now - live.busy_since) % 1.6) / 1.6) ^ 5
            local from = x + (-1 + 3.5 * eased) * 48 * sc
            local x1, x2 = math.max(x, from), math.min(x + w, from + 48 * sc)
            if x2 - x1 >= 1 then draw_rounded_rect(ass, x1, top, x2, top + h, h / 2, paper, "00", shown) end
            progress = ass.text
        end
        show_overlay("progress_overlay", 45, progress)
    end

    -- A picture that stands still: a ring at once, words and a dark layer once it is no passing stall.
    local function draw_stall(now, dt)
        local stall, sc = live.stall, ui_scale()
        local W, H = room_of(state.osd_width, state.osd_height)
        local text = tostring(stall.text or "")
        local dark = stall.ring and text ~= ""
        live.stall_alpha = clamp(live.stall_alpha + (dark and dt or -dt) / config.fade_duration, 0, 1)
        if (not stall.ring and text == "" and live.stall_alpha <= 0) or live.cover_alpha >= 1 then
            show_overlay("stall_overlay", 46, "")
            return
        end
        local ass = assdraw.ass_new()
        if live.stall_alpha > 0 then draw_rect(ass, 0, 0, W, H, "000000", "4D", live.stall_alpha) end
        if stall.ring then
            local turn = math.floor(now * 20) % 18
            draw_circle(ass, W / 2, H / 2, math.floor(20 * sc), "000000", "73", 1)
            draw_ring_arc(ass, W / 2, H / 2, 20 * sc, math.max(2, 2 * sc), 0, math.pi, paper, "CC")
            draw_ring_arc(ass, W / 2, H / 2, 20 * sc, math.max(2, 2 * sc), math.pi, math.pi, paper, "CC")
            draw_ring_arc(ass, W / 2, H / 2, 20 * sc, math.max(2, 2 * sc), -math.pi / 2 + turn * math.pi / 9, math.pi / 2, paper, "00")
        end
        if text ~= "" then
            local font = math.floor(12 * sc)
            text = live.fit(text, math.min(448 * sc, W - 32 * sc) - 24 * sc, font, true, bolder_weight.label)
            local half = live.measure(text, font, true, bolder_weight.label) / 2 + 12 * sc
            local top = stall.ring and H / 2 + 40 * sc or 72 * sc
            -- In a low window the channel's head begins there: the words then stand over the ring.
            local head = state.layout.live_head
            if stall.ring and head and top + 30 * sc > head.bottom - 90 * sc then top = H / 2 - 70 * sc end
            draw_rounded_rect(ass, W / 2 - half - 1, top - 1, W / 2 + half + 1, top + 31 * sc, 15 * sc + 1, "FFFFFF", "E1", 1)
            draw_rounded_rect(ass, W / 2 - half, top, W / 2 + half, top + 30 * sc, 15 * sc, "131010", "12", 1)
            draw_text(ass, W / 2, top + 15 * sc, ass_escape_text(text), font, paper, "00", 1, 5, nil, true, bolder_weight.label)
        end
        show_overlay("stall_overlay", 46, ass.text)
    end

    config.star_path = state.transport_path("m 12 2.6 l 14.9 8.5 l 21.4 9.4 l 16.7 14 l 17.8 20.5 l 12 17.4 l 6.2 20.5 l 7.3 14 l 2.6 9.4 l 9.1 8.5 l 12 2.6")
    local icons = {}
    function icons.star(ass, x, y, size, alpha, ma)
        if live.hud.favorite == "on" then
            state.draw_transport_path(ass, x, y, size, config.star_path, "24BFFB", alpha, ma)
            return
        end
        ass:new_event()
        ass:pos(x - size / 2, y - size / 2)
        ass:append(string.format("{\\an7\\bord%.2f\\shad0\\1a&HFF&\\3c&H%s&\\3a&H%s&\\fscx%.3f\\fscy%.3f\\p4}%s{\\p0}",
            size / 24 * 0.9, paper, blend_alpha(alpha, ma), size * 100 / 24, size * 100 / 24, config.star_path))
    end
    local function chevron(ass, x, y, size, alpha, ma, up)
        local w, h, t = size * 6 / 24, size * 3 / 24 * (up and -1 or 1), math.max(1.5, size * 1.75 / 24)
        draw_diagonal_stroke(ass, x - w, y - h, x, y + h, t, paper, alpha, ma)
        draw_diagonal_stroke(ass, x, y + h, x + w, y - h, t, paper, alpha, ma)
    end
    function icons.guide(ass, x, y, size, alpha, ma)
        -- Lucide Rows3: a box of three rows.
        local s, t = size * 9 / 24, math.max(1.5, size * 1.75 / 24)
        for _, line in ipairs({ -s, -size * 3 / 24, size * 3 / 24, s }) do draw_rect(ass, x - s, y + line - t / 2, x + s, y + line + t / 2, paper, alpha, ma) end
        draw_rect(ass, x - s - t / 2, y - s - t / 2, x - s + t / 2, y + s + t / 2, paper, alpha, ma)
        draw_rect(ass, x + s - t / 2, y - s - t / 2, x + s + t / 2, y + s + t / 2, paper, alpha, ma)
    end
    function icons.list(ass, x, y, size, alpha, ma)
        -- Lucide ListVideo: three lines, the last two short beside a play mark.
        local u, t = size / 24, math.max(1.5, size * 1.75 / 24)
        for _, line in ipairs({ { -9, 4, -6 }, { -9, 0, 0 }, { -9, 0, 6 } }) do
            draw_rect(ass, x + line[1] * u, y + line[3] * u - t / 2, x + line[2] * u, y + line[3] * u + t / 2, paper, alpha, ma)
        end
        draw_diagonal_stroke(ass, x + 4 * u, y, x + 9 * u, y + 3 * u, t, paper, alpha, ma)
        draw_diagonal_stroke(ass, x + 9 * u, y + 3 * u, x + 4 * u, y + 6 * u, t, paper, alpha, ma)
        draw_rect(ass, x + 4 * u - t / 2, y, x + 4 * u + t / 2, y + 6 * u, paper, alpha, ma)
    end

    local function draw_top(ass, L, ma)
        local sc = ui_scale()
        local exit = L.btn_exit
        draw_hud_surface(ass, "btn_exit", exit, ma, true)
        draw_exit_icon(ass, exit.label and exit.x + math.floor(24 * sc) or exit.cx, exit.cy, math.floor(22 * sc), paper, "00", ma)
        if exit.label then
            draw_text(ass, exit.x + math.floor(42 * sc), exit.cy, ass_escape_text(exit.label), math.floor(14 * sc), paper, "00", ma, 4, nil, true, bolder_weight.label)
        end
        local card = L.live_card
        draw_rounded_rect(ass, card.x - 1, card.y - 1, card.x + card.w + 1, card.y + card.h + 1, math.floor(16 * sc) + 1, "FFFFFF", "E1", ma)
        draw_rounded_rect(ass, card.x, card.y, card.x + card.w, card.y + card.h, math.floor(16 * sc), "131010", "12", ma)
        local size = math.floor(22 * sc)
        local info = L.btn_live_info
        if info then
            draw_hud_surface(ass, "btn_live_info", info, ma, false)
            draw_info_icon(ass, info.cx, info.cy, size, paper, "00", ma)
        end
        for name, icon in pairs({ btn_live_star = icons.star, btn_live_guide = icons.guide, btn_live_list = icons.list,
            btn_live_down = function(a, x, y, s, alpha, m) chevron(a, x, y, s, alpha, m, false) end,
            btn_live_up = function(a, x, y, s, alpha, m) chevron(a, x, y, s, alpha, m, true) end }) do
            local button = L[name]
            if button then
                draw_hud_surface(ass, name, button, ma, false, name == "btn_live_list" and live.browsing)
                icon(ass, button.label and button.x + math.floor(25 * sc) or button.cx, button.cy, size, live.enabled(name) and "00" or "94", ma)
                if button.label then
                    draw_text(ass, button.x + math.floor(42 * sc), button.cy, ass_escape_text(button.label), math.floor(14 * sc), paper, "00", ma, 4, nil, true, bolder_weight.label)
                end
            end
        end
    end

    local function draw_head(ass, L, W, sc, ma)
        local hud, roomy = live.hud, W >= 640 * sc
        local tile = live.head_tile(sc, roomy)
        local program = tostring(hud.program or "")
        local lines = live.head_lines(sc)
        local height = math.max(tile, lines)
        local top = L.live_head.bottom - height
        live.head_top = top
        local x = L.live_head.x
        draw_tile(ass, "head", math.floor(x), math.floor(top + (height - tile) / 2), tile, roomy and 14 or 12, ma)
        x = x + tile + math.floor((roomy and 16 or 12) * sc)
        local room = L.live_head.right - x
        -- On a low window the playback information stands beside the channel's lines, which give way to it.
        if live.on and state.stats_panel_rect and live.info_low() then room = math.min(room, math.floor(W * 0.48) - (x - L.live_head.x)) end
        local y = top + (height - lines) / 2
        local small, title_font = math.floor(13 * sc), math.floor(20 * sc)
        draw_text(ass, x, y + 9.75 * sc, channel_line(room, small, true, ash, paper), small, ash, "00", ma, 4, nil, true, bolder_weight.label)
        if program == "" then
            draw_text(ass, x, y + 33.5 * sc, ass_escape_text(live.fit(hud.unlisted, room, title_font, true, bolder_weight.emphasis)), title_font, ash, "00", ma, 4, nil, true, bolder_weight.emphasis)
            return
        end
        local badge = tostring(hud.badge or "")
        local badge_font = math.floor(10 * sc)
        local badge_w = badge ~= "" and live.measure(badge, badge_font, true, bolder_weight.badge) + 10 * sc or 0
        local title = live.fit(program, room - (badge_w > 0 and badge_w + 8 * sc or 0), title_font, true, bolder_weight.emphasis)
        draw_text(ass, x, y + 33.5 * sc, ass_escape_text(title), title_font, paper, "00", ma, 4, nil, true, bolder_weight.emphasis)
        if badge ~= "" then
            local bx, by = x + live.measure(title, title_font, true, bolder_weight.emphasis) + 8 * sc, y + 33.5 * sc
            if not hud.badge_live then draw_rounded_rect(ass, bx - 1, by - 9 * sc - 1, bx + badge_w + 1, by + 9 * sc + 1, 5 * sc, "FFFFFF", "B3", ma) end
            draw_rounded_rect(ass, bx, by - 9 * sc, bx + badge_w, by + 9 * sc, 4 * sc, hud.badge_live and "2626DC" or "000000", hud.badge_live and "00" or "4D", ma)
            draw_text(ass, bx + badge_w / 2, by, ass_escape_text(badge), badge_font, "FFFFFF", "00", ma, 5, nil, true, bolder_weight.badge)
        end
        -- The times and what is left keep their room; the episode's name gives way.
        local dot = "\xe2\x80\x82\xc2\xb7\xe2\x80\x82"
        local left = roomy and tostring(hud.left or "") ~= "" and (dot .. hud.left) or ""
        local episode = tostring(hud.episode or "")
        local spare = room - live.measure(tostring(hud.times or "") .. left, small)
        if episode ~= "" then episode = dot .. live.fit(episode, spare - live.measure(dot, small), small) end
        draw_text(ass, x, y + 56 * sc, ass_escape_text(live.fit(tostring(hud.times or "") .. episode .. left, room, small)), small, ash, "00", ma, 4, nil, false, bolder_weight.secondary)
        if tostring(hud.next_label or "") ~= "" then
            local font = math.floor(12 * sc)
            local lead = hud.next_label .. "  "
            local rest = live.fit(tostring(hud.next_time or "") .. "  " .. tostring(hud.next_title or ""), room - live.measure(lead, font, true), font)
            draw_text(ass, x, y + 78.5 * sc, "{\\1c&H" .. paper .. "&\\b1}" .. ass_escape_text(hud.next_label) .. "  {\\1c&H" .. ash .. "&\\b0}" .. ass_escape_text(rest),
                font, ash, "00", ma, 4)
        end
    end

    -- All of the bar is the session's window and its right end is live. What the channel holds is lit; the
    -- part from the earliest second to the thumb is the viewer's.
    local function draw_bar(ass, L, sc, ma)
        local bar, view = L.live_bar, live.bar
        if not view.seekable then
            -- With no window the bar is full and is not a control: its end is live.
            local half = math.max(1, math.floor(config.seek_height * sc / 2))
            draw_rounded_rect(ass, bar.x1, bar.y - half, bar.x2, bar.y + half, half, config.accent_color, "00", ma)
            return
        end
        local dragging = state.dragging_seek
        local over = dragging or (hud_input_available() and state.mouse_in_window and live.on_bar(state.mouse_x, state.mouse_y))
        local pointed = over and behind_at(state.mouse_x)
        if live.asked and mp.get_time() > live.asked.till then live.asked = nil end
        local shown = dragging and pointed or live.asked and live.asked.behind or tonumber(view.behind) or 0
        local span = math.max(1, tonumber(view.span) or 1)
        local function place(behind) return bar.x1 + (bar.x2 - bar.x1) * (1 - math.min(span, behind) / span) end
        local half = math.max(1, (over and config.seek_hover_height or config.seek_height) * sc / 2)
        local function fill(x1, x2, color, alpha)
            if x2 - x1 >= 1 then draw_rounded_rect(ass, x1, bar.y - half, x2, bar.y + half, math.min(half, (x2 - x1) / 2), color, alpha, ma) end
        end
        local from, thumb = place(tonumber(view.available) or 0), place(shown)
        live.thumb_x = thumb
        fill(bar.x1, bar.x2, "FFFFFF", "E6")
        fill(from, bar.x2, "FFFFFF", "BD")
        fill(from, thumb, config.accent_color, "00")
        local radius = config.seek_thumb_radius * sc * (over and 1.1 or 1)
        draw_circle(ass, thumb, bar.y, radius + math.floor(3 * sc), "000000", "B8", ma)
        draw_circle(ass, thumb, bar.y, radius, paper, "00", ma)
        if not pointed then return end

        -- The time under the pointer, or under the thumb it holds.
        local text = pointed <= 0 and tostring(live.hud.live or "") or ("\226\136\146" .. format_time(math.floor(pointed + 0.5)))
        local font = math.floor(14 * sc)
        local wide = live.measure(text, font, true, bolder_weight.label) / 2 + 12 * sc
        local x = clamp(place(pointed), bar.x1 + 26 * sc, bar.x2 - 26 * sc)
        local tip = bar.y - 22 * sc
        local bottom = tip - 6 * sc
        draw_rounded_rect(ass, x - wide - 1, bottom - 33 * sc, x + wide + 1, bottom + 1, 12 * sc + 1, "FFFFFF", "E1", ma)
        draw_rounded_rect(ass, x - wide, bottom - 32 * sc, x + wide, bottom, 12 * sc, "131010", "12", ma)
        ass:new_event()
        ass:pos(0, 0)
        ass:append(string.format("{\\an7\\bord0\\shad0\\1c&H131010&\\1a&H%s&\\p1}m %d %d l %d %d %d %d{\\p0}", blend_alpha("12", ma),
            math.floor(x - 6 * sc), math.floor(bottom), math.floor(x + 6 * sc), math.floor(bottom), math.floor(x), math.floor(tip)))
        draw_text(ass, x, bottom - 16 * sc, ass_escape_text(text), font, paper, "00", ma, 5, nil, true, bolder_weight.label)
    end

    local function draw_pill(ass, L, sc, ma, at_live)
        local pill, hud = L.btn_live, live.hud
        local touched = hud_interaction("btn_live", pill)
        local x1, x2, y1, y2 = pill.cx - pill.pill_w / 2, pill.cx + pill.pill_w / 2, pill.cy - 14 * sc, pill.cy + 14 * sc
        local label = paper
        local says = tostring(at_live and hud.live_text or hud.golive_text or "")
        if at_live then
            label = config.accent_foreground or "171414"
            draw_rounded_rect(ass, x1, y1, x2, y2, 14 * sc, config.accent_color, "00", ma)
        else
            draw_rounded_rect(ass, x1, y1, x2, y2, 14 * sc, "FFFFFF", "99", ma)
            draw_rounded_rect(ass, x1 + 1, y1 + 1, x2 - 1, y2 - 1, 14 * sc - 1, touched == "normal" and "3A3636" or "565252", "30", ma)
        end
        local pill_font = math.floor(11 * sc)
        local from = pill.cx - (14 * sc + live.measure(says, pill_font, true, bolder_weight.badge)) / 2
        draw_circle(ass, from + 4 * sc, pill.cy, math.max(2, math.floor(4 * sc)), label, at_live and "00" or "80", ma)
        draw_text(ass, from + 14 * sc, pill.cy, ass_escape_text(says), pill_font, label, "00", ma, 4, nil, true, bolder_weight.badge)
    end

    local function draw_bottom(ass, L, W, H, sc, ma)
        local gradient = math.max(math.floor(272 * sc), math.floor(H * 0.46))
        draw_scrim(ass, 0, H - gradient, W, H, { { 0, "FF" }, { 0.08, "F5" }, { 0.20, "DE" }, { 0.36, "B3" }, { 0.52, "75" },
            { 0.68, "42" }, { 0.84, "24" }, { 1, "14" } }, ma, 12)
        draw_head(ass, L, W, sc, ma)

        local hud, view = live.hud, live.bar
        if L.live_behind and tostring(view.clock or "") ~= "" then
            draw_text(ass, L.live_behind.x + L.live_behind.w, L.live_behind.cy, ass_escape_text(view.clock), math.floor(13 * sc), paper, "00", ma, 6, nil, true, bolder_weight.label)
        end
        draw_pill(ass, L, sc, ma, view.at_live)

        local size = math.floor(22 * sc)
        draw_hud_surface(ass, "btn_play", L.btn_play, ma, false)
        if state.pause then draw_play_icon(ass, L.btn_play.cx, L.btn_play.cy, size * 18 / 24, paper, "00", ma)
        else draw_pause_icon(ass, L.btn_play.cx, L.btn_play.cy, size * 18 / 24, paper, "00", ma) end
        -- Back on the left and forward on the right, as time runs on the bar. Dimmed where there is nowhere to go.
        for _, skip in ipairs({ { "btn_live_back", "back", state.video_skip_back }, { "btn_live_forward", "forward", state.video_skip_forward } }) do
            draw_hud_surface(ass, skip[1], L[skip[1]], ma, false)
            draw_skip_arrow_icon(ass, L[skip[1]].cx, L[skip[1]].cy, 33.6 * sc, paper, live.enabled(skip[1]) and "00" or "94", ma, skip[2], tostring(skip[3]))
        end
        draw_hud_surface(ass, "btn_volume", L.btn_volume, ma, false)
        draw_volume_icon(ass, L.btn_volume.cx, L.btn_volume.cy, math.floor(30 * sc), paper, "00", ma, state.mute and 0 or state.volume, state.mute)
        local volume = L.volume_bar
        if volume then
            local hovered = state.dragging_volume or (state.mouse_in_window and point_in_rect(state.mouse_x, state.mouse_y, L.volume_slider))
            local thick = math.max(3, math.floor((hovered and 6 or config.volume_bar_height) * sc)) / 2
            local level = volume.x + volume.w * clamp((state.dragging_volume and state.volume_drag_val or state.mute and 0 or state.volume) / 100, 0, 1)
            draw_rounded_rect(ass, volume.x, volume.cy - thick, volume.x + volume.w, volume.cy + thick, thick, "FFFFFF", "BF", ma)
            if level > volume.x + 1 then draw_rounded_rect(ass, volume.x, volume.cy - thick, level, volume.cy + thick, thick, paper, "00", ma) end
            if hovered then draw_circle(ass, level, volume.cy, math.floor(config.volume_thumb_radius * sc), paper, "00", ma) end
        end
        for index, name in ipairs(live.extra_buttons or {}) do
            local button, where = hud.buttons[index], L[name]
            local alpha = live.enabled(name) and "00" or "94"
            draw_hud_surface(ass, name, where, ma, false, button.icon == "info" and button.on)
            if button.icon == "info" then draw_info_icon(ass, where.cx, where.cy, size, paper, alpha, ma)
            else draw_captions_icon(ass, where.cx, where.cy, size, paper, alpha, ma, button.icon ~= "captions-off") end
        end
        draw_hud_surface(ass, "btn_fullscreen", L.btn_fullscreen, ma, false)
        draw_fullscreen_icon(ass, L.btn_fullscreen.cx, L.btn_fullscreen.cy, math.floor(30 * sc), paper, "00", ma, state.fullscreen)
        -- Last, for its bubble stands over the head.
        draw_bar(ass, L, sc, ma)
    end

    local function draw_focus(ass, L, sc, ma)
        local focus = state.controller_focus_name
        local where = focus == "volume_slider" and L.volume_slider or L[focus or ""]
        if not where or hud_interaction(focus, where) == "disabled" then return end
        local edge = math.max(1, math.floor(2 * sc))
        local x1, y1, x2, y2 = where.x - edge, where.y - edge, where.x + where.w + edge, where.y + where.h + edge
        draw_rect(ass, x1, y1, x2, y1 + edge, config.accent_color, "10", ma)
        draw_rect(ass, x1, y2 - edge, x2, y2, config.accent_color, "10", ma)
        draw_rect(ass, x1, y1, x1 + edge, y2, config.accent_color, "10", ma)
        draw_rect(ass, x2 - edge, y1, x2, y2, config.accent_color, "10", ma)
    end

    -- The host is told whether anybody sees the controls, of either kind of channel.
    local function tell_shown()
        local shown = not live.browsing and (state.visible or state.current_alpha > 0.01)
        if live.told_shown == shown then return end
        live.told_shown = shown
        send("silo-live-controls", shown and "true" or "false")
    end

    function live.render()
        compute_layout()
        local L, W, H, sc = state.layout, state.osd_width, state.osd_height, ui_scale()
        if W < 1 or H < 1 then return end
        local now = mp.get_time()
        local dt = clamp(now - live.last_draw, 0, 0.25)
        live.last_draw = now
        -- It is up at once, in the frame after the press, and goes with the first picture.
        if live.cover.on then live.cover_alpha = 1
        else live.cover_alpha = math.max(0, live.cover_alpha - dt / config.fade_duration) end
        draw_cover(now)
        draw_stall(now, dt)
        if state.stats_visible then live.tend_info() end

        tell_shown()
        local ma = live.browsing and 0 or state.current_alpha
        if ma <= 0.01 then
            show_bitmap("head")
            set_osc_overlay("", W, H)
            draw_captions(dt)
            return
        end
        local ass = assdraw.ass_new()
        local picture = ma * (1 - live.cover_alpha)
        if picture > 0.01 then
            draw_scrim(ass, 0, 0, W, math.max(math.floor(128 * sc), math.floor(H * 0.18)),
                { { 0, "57" }, { 0.35, "94" }, { 0.70, "D6" }, { 1, "FF" } }, picture, 10)
            draw_bottom(ass, L, W, H, sc, picture)
        else show_bitmap("head") end
        draw_top(ass, L, ma)
        draw_focus(ass, L, sc, ma)
        set_osc_overlay(ass.text, W, H)
        -- After the controls, which say how high they reach.
        draw_captions(dt)
    end

    ---------------------------------------------------------------- a program of a scheduled channel

    -- The library's HUD asks for these as it lays itself out, draws and is pressed. Without a program none does anything.

    function live.program_signature()
        if not live.program then return "" end
        local hud = live.hud
        return table.concat({ "", tostring(hud.guide), tostring(hud.channels), tostring(hud.guide_text), tostring(hud.channels_text),
            tostring(hud.live_text), tostring(hud.golive_text), tostring(state.strong_text) }, "\0")
    end

    -- The channel's lines stand over the bar: what floats above it keeps clear of them.
    function live.head_room(sc) return live.program and (64.5 + 22 + 16) * sc or 0 end

    function live.place_program(L, W, sc, side, title_apart)
        L.live_card, L.live_head, L.btn_live = nil, nil, nil
        for _, name in ipairs({ "btn_live_star", "btn_live_down", "btn_live_up", "btn_live_guide", "btn_live_list" }) do L[name] = nil end
        if not live.program then return end
        remeasure(W, state.osd_height)
        live.program_names = layout_top(L, W, sc)
        table.insert(live.program_names, 1, "btn_live")
        -- A channel has no minimized player to go to.
        L.btn_minimize = rect(-1000, -1000, 0, 0)
        local bar = L.seek_bar
        layout_pill(L, W, side, bar.draw_y, sc)
        L.time_remaining = nil
        bar.x2 = L.btn_live.x - math.floor(14 * sc)
        bar.w = bar.x2 - bar.x1
        L.live_head = { x = side + math.floor(4 * sc), bottom = bar.draw_y - math.floor(38 * sc), right = W - side }
        if title_apart then L.metadata.max_w = 0 end
    end

    -- Where the channel is on the bar, from 0 to 1.
    local function edge_share()
        if not live.program or (tonumber(state.duration) or 0) <= 0 then return nil end
        return clamp((tonumber(live.program.edge) or 0) / state.duration, 0, 1)
    end

    -- Nothing goes past the channel: neither does the thumb a pointer holds.
    function live.limit_drag()
        local edge = edge_share()
        if edge then state.seek_drag_pos = math.min(tonumber(state.seek_drag_pos) or 0, edge) end
    end

    function live.draw_edge(ass, bar, y, height, sc, ma)
        local edge = edge_share()
        if not edge then return end
        local x = bar.x1 + (bar.x2 - bar.x1) * edge
        if bar.x2 - x >= 1 then draw_rounded_rect(ass, x, y - height / 2, bar.x2, y + height / 2, math.min(height / 2, (bar.x2 - x) / 2), "000000", "66", ma) end
        draw_rounded_rect(ass, x - math.max(1, sc), y - 6 * sc, x + math.max(1, sc), y + 6 * sc, math.max(1, sc), config.accent_color, "00", ma)
    end

    -- The HUD comes in as the cover goes.
    function live.uncovered() return live.program and 1 - live.cover_alpha or 1 end

    function live.tend_program()
        if not live.program then return end
        local now = mp.get_time()
        local dt = clamp(now - live.last_draw, 0, 0.25)
        live.last_draw = now
        live.cover_alpha = live.cover.on and 1 or math.max(0, live.cover_alpha - dt / config.fade_duration)
        draw_cover(now)
        tell_shown()
        if live.browsing or state.current_alpha * live.uncovered() <= 0.01 then show_bitmap("head") end
    end

    function live.draw_program(ass, L, W, sc, ma)
        if not live.program or not L.live_head then return end
        if ma > 0.01 then
            draw_head(ass, L, W, sc, ma)
            draw_pill(ass, L, sc, ma, live.program.at_live == true)
        end
        -- They stood on the cover already.
        draw_top(ass, L, state.current_alpha)
    end

    function live.on_program(mx, my)
        if not live.program or live.browsing then return false end
        local L = state.layout
        return (L.live_card and point_in_rect(mx, my, L.live_card)) or (L.btn_live and point_in_rect(mx, my, L.btn_live)) or false
    end

    function live.press_program(mx, my)
        if not live.on_program(mx, my) then return false end
        consume_video_click()
        for _, name in ipairs(live.program_names) do
            local where = state.layout[name]
            if where and point_in_rect(mx, my, where) then
                if live.enabled(name) then live.activate(name) end
                break
            end
        end
        return true
    end

    ---------------------------------------------------------------- from the host

    -- Digits are nobody's without a channel: bound only while one is on, they open its list at that number.
    local function bind_digits(on)
        for digit = 0, 9 do
            local key, name = tostring(digit), "silo-live-digit-" .. digit
            if on then mp.add_forced_key_binding(key, name, function() send("silo-live-list", key) end, { repeatable = true })
            else mp.remove_key_binding(name) end
        end
    end

    -- Nothing of the title before may stay on the screen or answer a press.
    local function quiet_library()
        state.dragging_seek, state.dragging_volume = false, false
        dismiss_transport_menus_for_fade()
        state.skip_visible, state.next_ep_visible, state.next_ep_available = false, false, false
        state.next_ep_countdown_active, state.translation_buffering = false, false
        state.playback_failure_visible, state.playback_loading, state.playback_buffering = false, false, false
        state.transport_reloading, state.stats_visible = false, false
        render_skip_button()
        render_next_episode_button()
        render_next_episode_countdown()
        render_translation_buffering()
        render_playback_wait()
        render_playback_failure()
        render_stats()
    end

    function live.begin()
        if live.on or live.program then return end
        captions.set(false)
        captions.new_file()
        captions.owner = nil
        live.on = true
        bind_digits(true)
        live.cover_alpha, live.stall_alpha, live.busy_since = 0, 0, nil
        live.last_draw = mp.get_time()
        live.told_shown, live.told_layout, live.signature, live.scrim, live.frame = nil, nil, nil, false, nil
        live.browsing, live.tiles = false, {}
        live.bar, live.asked = { at_live = true }, nil
        quiet_library()
        show_osc()
        render_pause_indicator()
    end

    -- The program has its first picture: from here on the controls are the library's.
    function live.set_program(program)
        if program.on ~= true then return live.leave_program() end
        local entering = live.program == nil
        live.program = program
        if not entering then return end
        live.close_info()
        live.on = false
        captions.set(false)
        state.layout, live.rects, live.stall, live.stall_alpha = {}, nil, {}, 0
        state.pressed_control, state.dragging_volume, state.dragging_seek = nil, false, false
        show_overlay("stall_overlay", 46, "")
        show_overlay("captions_overlay", 30, "")
        show_osc()
    end

    -- It is over, or gone: the channel's own cover and controls take the screen again.
    function live.leave_program()
        if not live.program then return end
        live.program = nil
        live.on = true
        live.last_draw, live.signature = mp.get_time(), nil
        state.layout = {}
        local focus = state.controller_focus_name
        quiet_library()
        if focus and focus:sub(1, 9) == "btn_live_" then state.controller_focus_name = focus end
        show_osc()
        render_pause_indicator()
    end

    function live.hide()
        for _, name in ipairs({ "cover_overlay", "progress_overlay", "stall_overlay", "captions_overlay" }) do
            if live[name] then
                live[name].data = ""
                live[name]:update()
            end
        end
        for kind in pairs(live.overlay_ids) do show_bitmap(kind) end
    end

    function live.finish()
        if not live.on and not live.program then return end
        live.close_info()
        live.hide()
        captions.set(false)
        live.on, live.program = false, nil
        live.list_focus = nil
        bind_digits(false)
        live.hud, live.cover, live.shown_cover, live.stall = {}, { on = false }, {}, {}
        live.frame, live.tiles, live.rects = nil, {}, nil
        -- The library's HUD lays itself out anew.
        state.layout = {}
        state.pressed_control, state.controller_focus_name, state.dragging_volume, state.dragging_seek = nil, nil, false, false
        state.current_alpha, state.target_alpha, state.visible = 0, 0, false
        set_osc_overlay("", state.osd_width, state.osd_height)
        request_tick()
    end

    function live.set_cover(cover)
        if cover.on then live.leave_program() end
        local now, before = mp.get_time(), live.cover
        -- One wait can pass through several covers: it is one to the viewer. A refusal ends it.
        if cover.on and cover.busy then
            if not (before.on and before.busy) and not (live.busy_ended and now - live.busy_ended < 0.25) then live.busy_since = now end
        elseif before.on and before.busy then live.busy_ended = now end
        live.cover = cover
        if cover.on then
            live.shown_cover = cover
            state.dragging_seek, state.dragging_volume, live.asked = false, false, nil
        elseif before.on then
            -- The controls are counted from the first picture, not from the press.
            show_osc()
        end
        if cover.on and not before.on then
            show_osc()
            -- In the frame after the press, not at the next tick.
            if state.should_tick() then live.render() end
        end
    end

    function live.setup()
        local function parsed(run)
            return function(json, owner)
                local ok, data = pcall(utils.parse_json, json)
                if not ok or type(data) ~= "table" then return end
                live.begin()
                run(data, owner)
                request_tick()
            end
        end
        mp.register_script_message("osc-live-set", parsed(function(data, owner)
            if captions.owner ~= owner then
                captions.set(false)
                captions.new_file()
            end
            captions.owner = owner
            if data.channel_sequence ~= live.hud.channel_sequence then live.list_focus = nil end
            -- Another session, or none to tell about: the playback information was of the one before.
            if data.info ~= live.hud.info then live.close_info() end
            live.hud = data
        end))
        mp.register_script_message("osc-live-bar", parsed(function(data)
            live.bar = data
            if not data.seekable then live.cancel_drag() end
            -- One that was on its way before a drag ended says where the picture was.
            if live.asked and math.abs((tonumber(data.behind) or 0) - live.asked.behind) < 6 then live.asked = nil end
        end))
        mp.register_script_message("osc-live-cover", parsed(live.set_cover))
        mp.register_script_message("osc-live-program", parsed(live.set_program))
        mp.register_script_message("osc-live-stall", parsed(function(data) live.stall = data end))
        mp.register_event("start-file", captions.new_file)
        mp.register_event("seek", captions.discontinuity)
        mp.register_event("playback-restart", captions.restarted)
        mp.register_script_message("osc-live-captions", function(value, owner)
            if live.on and owner == captions.owner then captions.set(value == "true") end
        end)
        mp.register_script_message("osc-live-clear", live.finish)
        -- With what the list takes of the window: a share of its right, or of its bottom.
        mp.register_script_message("osc-live-browsing", function(value, right, bottom)
            local was_open = live.list_open()
            live.browsing = value == "true"
            if live.browsing and state.stats_visible then
                -- Force an update on return even if the rows haven't changed. An empty string
                -- keeps the panel open for the host, including if it closes while hidden.
                if state.stats_rows_sent then state.stats_rows_sent = "" end
                live.info_placed = nil
            end
            if live.program and state.stats_visible and was_open ~= live.list_open() then render_stats() end
            live.taken = { right = clamp(tonumber(right) or 0, 0, 0.95), bottom = clamp(tonumber(bottom) or 0, 0, 0.95) }
            if live.list_open() then
                -- A resize repeats the open message while the list owns focus.
                if not was_open then live.list_focus = state.controller_focus_name end
                live.cancel_drag()
                state.dragging_volume = false
                state.pressed_control, state.controller_focus_name = nil, nil
                if live.program then dismiss_transport_menus_for_fade() end
            elseif live.list_focus then
                for _, name in ipairs(focusable_transport_controls()) do
                    if name == live.list_focus then state.controller_focus_name = name; break end
                end
                live.list_focus = nil
            end
            show_osc()
            request_tick()
        end)
        -- What the cover stands on: "scrim" until there is a copy of the picture, then the copy.
        mp.register_script_message("osc-live-frame", function(kind, file, w, h, stride, steps, serial)
            if kind ~= "picture" then
                live.frame, live.scrim = nil, true
            else
                w, h, stride, steps = tonumber(w) or 0, tonumber(h) or 0, tonumber(stride) or 0, tonumber(steps) or 0
                if not file or w <= 0 or h <= 0 or stride < w * 4 or steps < 1 then return end
                live.frame, live.scrim = { file = file, w = w, h = h, stride = stride, steps = steps, serial = serial or "" }, false
            end
            request_tick()
        end)
        mp.register_script_message("osc-live-tile", function(kind, file, size, steps, serial)
            if kind == "clear" then live.tiles = {}
            elseif kind == "head" or kind == "cover" then
                size, steps = tonumber(size) or 0, tonumber(steps) or 0
                if not file or size <= 0 or steps < 1 then return end
                local before = live.tiles[kind]
                live.tiles[kind] = { file = file, w = size, h = size, stride = size * 4, steps = steps, serial = serial or "",
                    since = before and before.since or mp.get_time() }
            end
            request_tick()
        end)
        -- Page Up and Down change the channel. Without one they are nobody's.
        local function channel(way, held)
            if (live.on or live.program) and not live.browsing then send("silo-live-channel", way, held and "true" or "false") end
        end
        mp.register_script_message("osc-channel-key", function(way, held) channel(way == "up" and "up" or "down", held == "true") end)
        mp.add_forced_key_binding("PGUP", "silo-channel-up", function() channel("up") end)
        mp.add_forced_key_binding("PGDWN", "silo-channel-down", function() channel("down") end)
        local function go_live()
            if (live.on and not live.cover.on) or live.program then live.activate("btn_live") end
        end
        mp.add_forced_key_binding("l", "silo-go-live", go_live)
        mp.add_forced_key_binding("L", "silo-go-live-shift", go_live)
    end
end
state.define_live_tv()

-- A live channel's playback information: the button under the card, and the library player's panel with the
-- channel's rows. The host builds the rows and says them for as long as it is told that the panel is open.
function state.define_live_info()
    local live = state.live_tv

    -- Leave space for the header, a scrollable viewport and the full seek target below it.
    local function fits()
        local sc = ui_scale()
        return state.osd_width >= 320 * sc and state.osd_height >= 304 * sc
    end

    function live.info_offered() return live.on and not live.browsing and (live.hud.info or "") ~= "" and fits() end

    local function refresh_hover()
        if state.mouse_in_window then state.mouse_in_bar = state.hit_hud(state.mouse_x, state.mouse_y) end
    end

    function live.tell_info(open)
        if (live.info_told or false) == open then return end
        live.info_told = open
        live.info, live.info_placed = nil, nil
        mp.commandv("script-message", "silo-live-info", open and "true" or "false")
        if not open then
            compute_layout()
            refresh_hover()
        end
        -- Reverse a fade on keyboard open; restart the idle clock on close.
        show_osc()
    end

    function live.toggle_info() toggle_stats() end

    function live.close_info()
        if not live.info_told then return end
        state.stats_visible = false
        render_stats()
    end

    function live.info_low()
        local sc = ui_scale()
        return state.osd_height < 512 * sc and state.osd_width >= 608 * sc
    end

    -- Top left, down to above the channel's head; on a low window beside it, at the right.
    local function place()
        local W, H, sc = state.osd_width, state.osd_height, ui_scale()
        local roomy, head = W >= 640 * sc, state.layout.live_head
        local px = math.floor
        local where = { x = px((roomy and 32 or 16) * sc), y = px(80 * sc), w = math.min(px(352 * sc), W - px(96 * sc)) }
        local top = head and head.bottom - math.max(live.head_tile(sc, roomy), live.head_lines(sc)) or H - 224 * sc
        where.max_h = px(math.max(160 * sc, top - 32 * sc - where.y))
        if live.info_low() then
            where.w = px(W * 0.5 - 80 * sc)
            where.x = px(W - 80 * sc) - where.w
            where.max_h = px(math.max(96 * sc, H - 224 * sc))
        end
        local bar = state.layout.live_bar
        if bar then where.max_h = math.min(where.max_h, px(bar.y - 24 * sc) - where.y) end
        return where
    end

    local function placed_as(where)
        return table.concat({ state.osd_width, state.osd_height, tostring(live.browsing), where.x, where.y, where.w, where.max_h }, " ")
    end

    -- The cover's bitmap is above every text: while both are up it leaves the panel its own ground.
    function live.info_hole()
        local panel = state.stats_panel_rect
        if not live.info_told or not live.cover.on or not panel then return "" end
        return table.concat({ panel.x, panel.y, panel.w, panel.h }, " ")
    end

    function live.on_panel(mx, my)
        local panel = live.info_told and state.stats_panel_rect
        return panel and point_in_rect(mx, my, panel) or false
    end

    function live.on_info(mx, my)
        local button = state.layout.btn_live_info
        return (button and point_in_rect(mx, my, button)) or live.on_panel(mx, my)
    end

    -- The panel takes its own presses: its Close, and nothing under it.
    function live.press_info(mx, my)
        local panel = live.info_told and state.stats_panel_rect
        if not panel then return false end
        if state.stats_close_rect and point_in_rect(mx, my, state.stats_close_rect) then
            consume_video_click()
            state.stats_visible = false
            render_stats()
            return true
        end
        if not point_in_rect(mx, my, panel) then return false end
        consume_video_click()
        return true
    end

    -- render_stats hands over while a channel is on. Nothing is drawn before the first rows are here.
    function live.render_info()
        update_osd_dimensions()
        compute_layout()
        if not fits() then
            state.stats_visible = false
            return render_stats()
        end
        live.tell_info(true)
        local where = place()
        live.info_placed = placed_as(where)
        if live.browsing or not live.info then
            state.stats_panel_rect, state.stats_scroll_max = nil, 0
            refresh_hover()
            if state.stats_overlay then
                state.stats_overlay.data = ""
                state.stats_overlay:update()
            end
            return
        end
        where.title = live.info.title
        local sections = {}
        for _, section in ipairs(live.info.sections or {}) do
            local rows = {}
            for _, row in ipairs(section.rows or {}) do
                rows[#rows + 1] = { id = row.id, label = tostring(row.label or ""), value = tostring(row.value or "") }
            end
            sections[#sections + 1] = { header = section.header, rows = rows }
        end
        -- Keep the snapshot's original locale even when redisplaying cached rows after browsing.
        if sections[1] then sections[1].locale_generation = live.info.locale_generation end
        state.draw_stats_panel(sections, where)
        refresh_hover()
        request_tick()
    end

    -- A window that changed its size, or a head that changed its height, moves the panel with it.
    function live.tend_info()
        if live.info_told and live.info_placed ~= placed_as(place()) then render_stats() end
    end

    mp.register_script_message("osc-live-info", function(json)
        if not live.info_told then return end
        local ok, data = pcall(require("mp.utils").parse_json, json)
        if not ok or type(data) ~= "table" then return end
        live.info = data
        render_stats()
    end)
end

-- A scheduled channel's logo over the program's picture (WebUI OnScreenLogo.tsx). The host says when the
-- program's position has it up, and makes the bitmap in its strengths (ten: it fades for a second); here are
-- its corner, its small moves, and what keeps it away: the cover, the controls, which use the same corners,
-- and a subtitle line in its half of the picture, for mpv draws bitmaps above subtitles. Overlay id 23.
function state.define_screen_logo()
    local live = state.live_tv
    local utils = require("mp.utils")
    local logo = { alpha = 0, last = 0, x = 0, y = 0, quiet_until = 0 }
    live.screen_logo = logo

    local function hide_bitmap()
        if not logo.shown then return end
        pcall(mp.command_native, { name = "overlay-remove", id = 23 })
        logo.shown = nil
    end

    function logo.remove()
        logo.alpha = 0
        hide_bitmap()
    end

    -- What the corners are of: the fitted picture, once its shape is known, or the whole player.
    local function area_of(anchor)
        local W, H = state.osd_width, state.osd_height
        if W < 1 or H < 1 then return nil end
        if anchor == "picture" then
            local dim = mp.get_property_native("osd-dimensions")
            if not ((tonumber(mp.get_property_native("video-out-params/aspect")) or 0) > 0 and dim and dim.ml) then return nil end
            -- A picture cropped to fill reaches past the window: the window's corners are its own.
            if dim.ml >= 0 and dim.mr >= 0 and dim.mt >= 0 and dim.mb >= 0 then
                return { x = dim.ml, y = dim.mt, w = W - dim.ml - dim.mr, h = H - dim.mt - dim.mb }
            end
        end
        if not live.browsing then return { x = 0, y = 0, w = W, h = H } end
        return { x = 0, y = 0, w = W * (1 - live.taken.right), h = H * (1 - live.taken.bottom) }
    end

    -- A subtitle line is on in the half of this corner. A line with its own alignment says where it stands.
    local function line_in(corner)
        if mp.get_property_native("sub-visibility") == false then return false end
        local text = mp.get_property_native("sub-text")
        -- A picture-based line has no text, only a time.
        if (text == nil or text == "") and mp.get_property_native("sub-start") == nil then return false end
        local usual = mp.get_property_native("sub-align-y") == "top" and "top" or "bottom"
        local half = corner:find("top", 1, true) and "top" or "bottom"
        local lines = mp.get_property_native("sub-text/ass")
        if type(lines) ~= "string" or lines == "" then return usual == half end
        for line in lines:gmatch("[^\n]+") do
            -- Alignment is only the anchor of a positioned event. Its ASS canvas is not known here.
            if line:find("\\pos%s*%(") or line:find("\\move%s*%(") then return true end
            local at = tonumber(line:match("\\an(%d)"))
            local where = not at and usual or (at >= 7 and "top") or (at <= 3 and "bottom")
            if where == half then return true end
        end
        return false
    end

    function logo.tend()
        local now = mp.get_time()
        local dt = clamp(now - logo.last, 0, 0.25)
        logo.last = now
        local data = logo.data
        if not (live.program and data and data.serial and live.cover_alpha <= 0) then return logo.remove() end
        local area = area_of(data.anchor)
        local box = area and math.floor(area.w * (tonumber(data.width) or 0) / 100 + 0.5) or 0
        if box < 1 then return logo.remove() end
        local image = logo.image
        if image and image.of ~= data.serial then image = nil end
        -- Asked for as soon as the size is known, so that it is there when it is first wanted.
        local size = math.min(box, 1024)
        local asked = data.serial .. "/" .. size
        if logo.asked ~= asked then
            logo.asked = asked
            mp.commandv("script-message", "silo-live-logo-box", tostring(size), string.format("%d", data.serial))
        end
        if not image or (not data.up and logo.alpha <= 0) then return logo.remove() end

        local controls = not live.browsing and (state.visible or state.current_alpha > 0.01)
        local line = line_in(data.corner)
        -- It does not come back for the breath between two lines.
        if line then logo.quiet_until = now + 1 end
        local wanted = data.up and not controls and not state.stats_visible and now >= logo.quiet_until
        -- It makes way for what it would cover as fast as the controls come.
        local seconds = (controls or line or state.stats_visible) and config.fade_duration or 1
        logo.alpha = clamp(logo.alpha + (wanted and dt or -dt) / seconds, 0, 1)

        -- The move to its next place takes a second; unseen it is simply there.
        local x, y = tonumber(data.shift_x) or 0, tonumber(data.shift_y) or 0
        if logo.alpha <= 0 then logo.x, logo.y = x, y
        else logo.x, logo.y = logo.x + clamp(x - logo.x, -dt, dt), logo.y + clamp(y - logo.y, -dt, dt) end

        local step = math.floor(logo.alpha * image.steps + 0.5)
        if step <= 0 then return hide_bitmap() end
        -- Until the bitmap of this size is here, the one there is is scaled to it.
        local scale = box / image.box
        local corner = tostring(data.corner)
        local margin_x = area.w * (tonumber(data.margin_x) or 0) / 100
        local margin_y = area.w * (tonumber(data.margin_y) or 0) / 100
        local left = corner:find("left", 1, true) and area.x + margin_x or area.x + area.w - margin_x - image.draw_w * scale
        local top = corner:find("top", 1, true) and area.y + margin_y or area.y + area.h - margin_y - image.draw_h * scale
        -- A step of its moves is 0.2 % of that width.
        left = math.floor(left + logo.x * area.w * 0.002 - image.pad * scale + 0.5)
        top = math.floor(top + logo.y * area.w * 0.002 - image.pad * scale + 0.5)
        local width, height = math.floor(image.w * scale + 0.5), math.floor(image.h * scale + 0.5)
        local signature = table.concat({ image.file, image.serial, step, left, top, width, height }, "|")
        if logo.shown ~= signature then
            if now < image.retry_at then return end
            local ok, _, err = pcall(mp.command_native, {
                name = "overlay-add", id = 23, x = left, y = top, file = image.file, offset = (step - 1) * image.stride * image.h,
                fmt = "bgra", w = image.w, h = image.h, stride = image.stride, dw = width, dh = height,
            })
            if not ok or err then
                hide_bitmap()
                -- A temporary mapping failure can outlast the fade, even at a fixed size.
                image.failures = math.min(image.failures + 1, 5)
                image.retry_at = now + 0.25 * 2 ^ (image.failures - 1)
                return
            end
            image.failures, logo.shown = 0, signature
        end
        if wanted and data.tune and not logo.acknowledged then
            logo.acknowledged = true
            mp.commandv("script-message", "silo-live-logo-shown", string.format("%d", data.serial))
        end
    end

    -- Whatever takes the channel's drawings off the screen takes this one too.
    -- At once, not at the next tick: a program's cover is drawn in the turn it is told of.
    local hide, finish, leave = live.hide, live.finish, live.leave_program
    function live.hide()
        logo.remove()
        hide()
    end
    function live.leave_program()
        logo.remove()
        leave()
    end
    function live.finish()
        finish()
        logo.data, logo.image, logo.asked, logo.quiet_until = nil, nil, nil, 0
    end

    function logo.setup()
        mp.register_script_message("osc-live-logo", function(json)
            local ok, data = pcall(utils.parse_json, json)
            if not ok or type(data) ~= "table" then return end
            if not logo.data or logo.data.serial ~= data.serial then
                logo.remove()
                logo.image, logo.asked, logo.acknowledged = nil, nil, nil
            end
            if not data.tune then logo.acknowledged = nil end
            logo.data = data
            request_tick()
        end)
        mp.register_script_message("osc-live-logo-image", function(of, file, w, h, stride, pad, draw_w, draw_h, box, steps, serial)
            if not logo.data or logo.data.serial ~= tonumber(of) then return end
            local image = { of = tonumber(of), failures = 0, retry_at = 0, file = file, w = tonumber(w), h = tonumber(h), stride = tonumber(stride), pad = tonumber(pad),
                draw_w = tonumber(draw_w), draw_h = tonumber(draw_h), box = tonumber(box), steps = tonumber(steps), serial = serial or "" }
            if not (image.of and file and image.w and image.h and image.stride and image.pad and image.draw_w and image.draw_h
                and image.box and image.box > 0 and image.steps and image.steps >= 1) then return end
            local revision = tonumber(serial)
            if not revision or (logo.image and revision < tonumber(logo.image.serial)) then return end
            -- A lost receipt can cause a resend. Preserve the fade and any mapping cooldown.
            if not logo.image or logo.image.serial ~= serial then logo.image = image end
            mp.commandv("script-message", "silo-live-logo-received", of, box, serial)
            request_tick()
        end)
    end
end
state.define_screen_logo()

--------------------------------------------------------------------------------
-- Script Messages (for host app communication)
--------------------------------------------------------------------------------

local function setup_script_messages()
    mp.register_script_message("osc-native-more-action", function(token, sequence, id)
        local closed = state.native_more_closed
        if not closed or state.native_menu_request or token ~= state.native_more_scope
            or closed.owner ~= token or closed.sequence ~= tonumber(sequence)
            or closed.sequence ~= state.native_menu_sequence then return end
        local controls = {
            audio = "btn_audio", chapters = "btn_chapters", stats = "btn_stats", pip = "btn_pip",
            fill = "btn_fill", ["volume-down"] = "btn_volume_down", ["volume-up"] = "btn_volume_up", mute = "btn_volume",
            report = "btn_report", markers = "btn_markers",
        }
        local control = controls[id]
        if not control then return end
        state.native_more_closed = nil
        if state.playback_failure_visible or state.playback_loading or state.osc_disabled or state.post_roll_active then return end
        -- Dispatch this accepted utility intent directly. A newly arrived
        -- buffering prompt must never reinterpret it as Lower/Restore.
        activate_utility_control(control, closed.focus_name ~= nil)
        if not state.native_menu_request then
            compute_layout()
            state.controller_focus_name = closed.focus_name and state.layout[closed.focus_name] and closed.focus_name or nil
        end
    end)
    mp.register_script_message('osc-native-dialog-opening', function(token, sequence)
        local request = state.native_menu_request
        if request and request.owner == token and request.sequence == tonumber(sequence) then
            state.native_dialog_request = {owner=token,sequence=request.sequence,kind=request.kind,focus_name=request.focus_name}
        end
    end)
    mp.register_script_message('osc-native-dialog-closed', function(token, sequence, restore)
        local request = state.native_dialog_request
        if not request or request.owner ~= token or request.sequence ~= tonumber(sequence) then return end
        state.native_dialog_request = nil
        if restore == 'true' and not state.osc_disabled and request.focus_name then
            state.controller_focus_name = request.focus_name; show_osc(); request_tick()
        end
    end)
    local native_scope_order = {'subtitle','audio','quality','speed','party','chapters','more'}
    local function set_native_scope(kind, token)
        local availability_changed = false
        if kind == 'audio' then
            -- Revocation must not silently reopen the ASS fallback.
            local legacy = token == 'legacy'
            availability_changed = not state.native_audio_capable or state.native_audio_legacy ~= legacy
            state.native_audio_capable = true
            state.native_audio_legacy = legacy
            if not legacy and state.audio_menu_visible then
                state.audio_menu_visible = false
                if state.keyboard_menu_kind == 'audio' then set_keyboard_transport_menu('audio', false) end
                render_audio_menu()
            end
        end
        local scope = token and #token == 32 and token:match('^%x+$') and token or nil
        local key = 'native_' .. kind .. '_scope'
        if scope == state[key] then
            if availability_changed then request_tick() end
            return
        end
        if kind == 'party' then
            state.watch_party_end_confirm = false
            state.watch_party_actions = {}
        end
        if scope and state.native_dialog_request and state.native_dialog_request.kind == kind
            and state.native_dialog_request.owner ~= scope then state.native_dialog_request = nil end
        if kind == 'quality' or kind == 'speed' then state.native_speed_handoff = nil end
        local request = state.native_menu_request
        if request and (request.kind == kind or (not request.kind and kind == 'audio')) then
            state.native_menu_request = nil
            render_pause_indicator()
        end
        if kind == "more" then state.native_more_closed = nil end
        if kind == "subtitle" and scope and state.native_subtitle_dialog_request
            and state.native_subtitle_dialog_request.owner ~= scope then state.native_subtitle_dialog_request = nil end
        state[key] = scope
        -- Sequences span all kinds sharing one host/gate. Rotating an
        -- unrelated capability cannot reset a live request sequence.
        request_tick()
    end
    for _, menu_kind in ipairs(native_scope_order) do
        local kind = menu_kind
        mp.register_script_message('osc-native-' .. kind .. '-scope', function(token) set_native_scope(kind, token) end)
    end
    mp.register_script_message('osc-native-scopes', function(...)
        for index, kind in ipairs(native_scope_order) do set_native_scope(kind, select(index, ...)) end
    end)
    mp.register_script_message('osc-native-speed-handoff', function(token, sequence)
        -- The first host must acknowledge close/release before a second request.
        -- A rotated scope or newer intent retires this exact handoff.
        local closed = state.native_speed_handoff
        if not closed or closed.owner ~= token or closed.sequence ~= tonumber(sequence) then return end
        state.native_speed_handoff = nil
        if state.native_menu_request or state.native_quality_scope ~= token or state.native_speed_scope ~= token
            or tonumber(sequence) ~= state.native_menu_sequence then return end
        open_native_menu('speed', closed.focus_name ~= nil)
    end)
    mp.register_script_message("osc-native-menu-closed", function(token, sequence, consume)
        local request = state.native_menu_request
        if not request or request.owner ~= token or request.sequence ~= tonumber(sequence) then return end
        if request.kind == "more" then
            state.native_more_closed = { owner = request.owner, sequence = request.sequence, focus_name = request.focus_name }
        elseif request.kind == 'quality' then
            state.native_speed_handoff = {owner=request.owner,sequence=request.sequence,focus_name=request.focus_name}
        end
        state.native_menu_request = nil
        render_pause_indicator()
        if consume == "true" then state.native_menu_pointer_block = request end
        if not state.osc_disabled and not native_dialog_active() then
            state.controller_focus_name = request.focus_name
            show_osc()
        end
        request_tick()
    end)
    -- Host app can send mouse coordinates explicitly
    -- This is the primary mouse tracking method when embedded with wid=
    mp.register_script_message("osc-mouse-move", function(x, y, screen_moved)
        if state.native_menu_request or native_dialog_active() then return end
        local mx = tonumber(x)
        local my = tonumber(y)
        if not mx or not my then return end
        local moved = mx ~= state.mouse_x or my ~= state.mouse_y
        -- The desktop host compares screen points, which remain stable when
        -- fullscreen changes the popup's origin. Retain two-argument callers.
        if screen_moved ~= nil then moved = screen_moved == "true" end
        state.mouse_x = mx
        state.mouse_y = my
        -- WM_MOUSEMOVE is the desktop host's authoritative enter signal.
        -- A hidden/post-roll popup may never receive a separate mpv
        -- mouse_enter binding when it is expanded again.
        state.mouse_in_window = true

        -- Only real movement transfers input ownership from the controller.
        if moved then
            state.controller_focus_name = nil
            show_osc()
        end

        -- Check if mouse is over the bar area
        compute_layout()
        local L = state.layout
        if L.bar_hit then
            state.mouse_in_bar = state.hit_hud(mx, my)
        end

        -- Handle seek drag
        if state.dragging_seek then
            local sb = L.seek_bar
            if sb then
                local ratio = clamp((mx - sb.x1) / (sb.x2 - sb.x1), 0, 1)
                state.seek_drag_pos = ratio
            end
        end

        -- Handle volume drag
        if state.dragging_volume then
            local vb = L.volume_bar
            if vb then
                local ratio = clamp((mx - vb.x) / vb.w, 0, 1)
                state.volume_drag_val = ratio * 100
                mp.commandv("set", "volume", tostring(state.volume_drag_val))
            end
        end
        state.drag_marker_edge(mx)
        state.point_marker_cursor()
    end)

    -- Host app can send mouse button events
    mp.register_script_message("osc-mouse-down", function(x, y, press)
        local previous = state.first_slider
        state.first_slider = nil
        if state.native_menu_request or native_dialog_active() then return end
        state.mouse_x = tonumber(x) or state.mouse_x
        state.mouse_y = tonumber(y) or state.mouse_y
        if press == "double" then
            if not previous or not hud_input_available() or state.native_menu_pointer_block or state.party_countdown then return end
            compute_layout()
            local mx, my = state.mouse_x, state.mouse_y
            if not state.live_tv.on then
                if point_on_floating_action_button(mx, my) or point_on_next_episode_countdown_action(mx, my)
                    or state.watch_party_end_confirm then return end
                if state.stats_visible and state.stats_panel_rect and point_in_rect(mx, my, state.stats_panel_rect)
                    and previous ~= "seek" and previous ~= "marker" then return end
                for _, item in ipairs(state.watch_party_actions or {}) do
                    if point_in_rect(mx, my, item) then return end
                end
            end
            state.press_slider(mx, my, previous)
            return
        end
        state.native_menu_pointer_block = nil
        state.first_slider = handle_mouse_down()
    end)

    mp.register_script_message("osc-mouse-down-right", function(x, y)
        if state.native_menu_request or native_dialog_active() then return end
        state.mouse_x = tonumber(x) or state.mouse_x
        state.mouse_y = tonumber(y) or state.mouse_y
        handle_mouse_down_right()
    end)

    mp.register_script_message("osc-mouse-up", function(x, y)
        if state.native_menu_request or native_dialog_active() then return end
        if x and y then
            state.mouse_x = tonumber(x) or state.mouse_x
            state.mouse_y = tonumber(y) or state.mouse_y
        end
        handle_mouse_up()
    end)

    mp.register_script_message("osc-mouse-cancel", function()
        state.first_slider = nil
        if state.live_tv.on then state.live_tv.cancel_drag() end
        state.dragging_seek, state.dragging_volume = false, false
        state.finish_marker_edge()
        handle_mouse_leave()
    end)

    mp.register_script_message("osc-mouse-leave", function()
        handle_mouse_leave()
    end)

    mp.register_script_message("osc-mouse-enter", function()
        handle_mouse_enter()
    end)

    -- Host app can set play method info for stats display
    mp.register_script_message("osc-set-play-method", function(method)
        mp.set_property("user-data/play-method", method or "")
    end)

    -- Canonical media timeline supplied by the native host. Progressive
    -- remuxes and copy-HLS windows begin at raw player time zero after a seek,
    -- so their offset must be added for progress, markers, and seek targets.
    mp.register_script_message("osc-set-timeline", function(offset, duration, can_seek_anywhere)
        state.timeline_offset = math.max(tonumber(offset) or 0, 0)
        state.media_duration = math.max(tonumber(duration) or 0, 0)
        state.can_seek_anywhere = can_seek_anywhere == "true"
        update_media_timeline()
    end)

    -- Host can toggle visibility
    mp.register_script_message("osc-show", function()
        show_osc()
    end)

    mp.register_script_message("osc-hide", function()
        hide_osc()
    end)

    -- Host can toggle stats
    mp.register_script_message("osc-toggle-stats", function()
        if native_dialog_active() then return end
        toggle_stats()
    end)

    -- Host can query if mouse is over OSC (to decide whether to pass clicks to video)
    mp.register_script_message("osc-hit-test", function(x, y)
        local mx = tonumber(x) or 0
        local my = tonumber(y) or 0
        compute_layout()
        local L = state.layout
        local hit = state.playback_failure_visible or point_on_floating_action_button(mx, my) or state.live_tv.on_panel(mx, my)
        if not hit and state.current_alpha > 0.1 and L.bar_hit then
            hit = state.hit_hud(mx, my)
        end
        mp.commandv("script-message", "osc-hit-test-result", tostring(hit))
    end)

    -- Host sends this after a clean quick left-click. If the point isn't on
    -- any OSC chrome (bar, menu overlay, stats panel), we toggle pause so
    -- clicking the video body works like every other media player.
    mp.register_script_message("osc-video-click", function(x, y)
        if state.live_tv.list_open() or state.native_menu_request or native_dialog_active() then return end
        if state.native_menu_pointer_block then return end
        if state.playback_failure_visible then return end
        if mp.get_time() <= (state.ignore_video_click_until or 0) then
            return
        end

        local mx = tonumber(x) or 0
        local my = tonumber(y) or 0
        compute_layout()
        local L = state.layout
        if state.live_tv.on then return state.live_tv.video_click(mx, my) end

        -- Floating action buttons are OSC chrome even when the bottom bar is
        -- hidden. A click here must never fall through into pause toggling.
        if point_on_floating_action_button(mx, my) then
            return
        end

        -- Any menu overlay open? Let that handle its own clicks.
        if state.compact_menu_visible or state.subtitle_menu_visible or state.quality_menu_visible
            or state.audio_menu_visible or state.chapter_menu_visible then
            return
        end

        -- Click inside visible OSC bar? The regular osc-mouse-up flow already
        -- handled that element — don't toggle pause.
        if state.current_alpha > 0.1 and state.hit_hud(mx, my) then
            return
        end

        -- Top chrome owns its click just like the bottom transport rail.
        if not state.osc_disabled and state.current_alpha > 0.1
            and (point_in_rect(mx, my, L.btn_exit) or point_in_rect(mx, my, L.btn_minimize) or state.point_on_back_pill(mx, my)) then
            return
        end

        -- Click on the video body — toggle pause.
        mp.commandv("script-message", "silo-pause-toggle")
    end)

    mp.register_script_message("osc-controller-nav", function(direction)
        local normalized = (direction == "left" or direction == "up"
            or direction == "down" or direction == "right") and direction or "right"
        move_controller_focus(normalized)
    end)

    mp.register_script_message("osc-controller-activate", function()
        if not activate_keyboard_menu_item() then
            activate_controller_focus()
        end
    end)
end

--------------------------------------------------------------------------------
-- Initialization
--------------------------------------------------------------------------------

local function init()
    msg.info("Silo OSC initializing...")

    -- Disable built-in OSC
    mp.commandv("set", "options/osc", "no")

    -- Initialize state
    state.last_fade_time = mp.get_time()
    state.current_alpha = 0
    state.target_alpha = 0

    -- Set up property observers
    observe_properties()

    -- Set up key bindings
    setup_key_bindings()

    -- Set up script messages for host app communication
    setup_script_messages()
    state.live_tv.setup()
    state.define_live_info()
    state.live_tv.screen_logo.setup()

    -- Create overlays
    state.osc_overlay = mp.create_osd_overlay("ass-events")
    state.osc_overlay_shown = false
    state.stats_overlay = mp.create_osd_overlay("ass-events")

    state.tick_timer = mp.add_periodic_timer(1 / 30, function()
        if state.should_tick() then
            tick()
        else
            state.suspend_idle_osc()
        end
    end)

    mp.register_script_message("osc-marker-seek-landed", function(target, position)
        local pending = state.marker_prompts.pending
        target, position = tonumber(target), tonumber(position)
        if not pending or not pending.automatic or not target or not position then return end
        -- The request carries the original marker end; only the landing is duration-clamped.
        if math.abs(target - pending.prompt.target) < 0.001 and position > pending.origin and position <= pending.target then
            pending.tracked_landing = true
            state.settle_marker_skip(state.time_pos, mp.get_time())
        end
    end)

    mp.register_event("seek", function()
        local pending = state.marker_prompts.pending
        if pending then
            -- Account for time-pos updates since the last tick before arming
            -- the next movement, including a jump delivered before its event.
            state.settle_marker_skip(state.time_pos, mp.get_time())
            pending.seek = true
        end
    end)

    -- Show OSC briefly on file load
    mp.register_event("file-loaded", function()
        local pending = state.marker_prompts.pending
        if pending and pending.reload_at then pending.seek = true end
        -- Going from channel to channel by keyboard keeps its place.
        local kept_focus = state.live_tv.on and state.controller_focus_name or nil
        dismiss_transport_menus_for_fade()
        state.controller_focus_name = kept_focus
        state.subtitle_ai_mode = nil
        state.idle = false
        -- Reset drag state from previous session (mpv instance is reused)
        state.first_slider = nil
        state.finish_marker_edge()
        state.dragging_seek = false
        state.dragging_volume = false
        state.seek_drag_pos = 0
        state.restore_subtitle_focus_after_dialog = false
        -- The mpv process and Lua VM are reused across content. Never carry
        -- episode-only transport slots or post-roll actions into the next
        -- file while the native host resolves that file's real context.
        state.series_context = false
        state.prev_ep_available = false
        state.next_ep_available = false
        state.next_ep_visible = false
        state.next_ep_detail = nil
        state.next_ep_still, state.next_ep_still_requested = nil, nil
        state.connection_outage = false
        state.next_ep_countdown_active = false
        state.next_ep_countdown_cancelled = false
        state.next_ep_countdown_started_at = 0
        state.next_ep_countdown_remaining = 10
        state.post_roll_active = false
        render_next_episode_button()
        render_next_episode_countdown()
        show_osc()
    end)

    -- Clean up all overlays and timers on shutdown
    mp.register_event("shutdown", function()
        if state.osc_overlay then state.osc_overlay:remove() end
        if state.stats_overlay then state.stats_overlay:remove() end
        if state.subtitle_menu_overlay then state.subtitle_menu_overlay:remove() end
        if state.quality_menu_overlay then state.quality_menu_overlay:remove() end
        if state.notice_overlay then state.notice_overlay:remove() end
        if state.subtitle_sync_overlay then state.subtitle_sync_overlay:remove() end
        if state.subtitle_sync_timer then state.subtitle_sync_timer:kill() end
        if state.skip_overlay then state.skip_overlay:remove() end
        if state.companion_chip_overlay then state.companion_chip_overlay:remove() end
        if state.text_probe then state.text_probe:remove() end
        if state.next_ep_overlay then state.next_ep_overlay:remove() end
        if state.next_ep_countdown_overlay then state.next_ep_countdown_overlay:remove() end
        if state.translation_buffering_overlay then state.translation_buffering_overlay:remove() end
        if state.playback_wait_overlay then state.playback_wait_overlay:remove() end
        if state.tick_timer then state.tick_timer:kill() end
        if state.hide_timer then state.hide_timer:kill() end
        if state.notice_timer then state.notice_timer:kill() end
        if state.playback_buffering_timer then state.playback_buffering_timer:kill() end
    end)

    msg.info("Silo OSC initialized successfully")
end

-- Run initialization
init()
