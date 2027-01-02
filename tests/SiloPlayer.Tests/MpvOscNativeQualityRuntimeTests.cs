namespace SiloPlayer.Tests;

public sealed partial class MpvOscRuntimeTests
{
    [Fact]
    public void NativeQualityArrivalRecomputesTheExistingHudWithoutRequiringResize()
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: """
            local s=osc_test_state
            s.quality_info=nil
            osc_test_layout()
            local before=s.layout.btn_quality==nil
            native_handlers['osc-set-quality-info']('{"versions":[{"file_id":41},{"file_id":71}],"qualities":[{"id":"auto"},{"id":"720p"}]}')
            osc_test_layout()
            mp.set_property('user-data/native-quality-result',tostring(before)..':'..tostring(s.layout.btn_quality~=nil))
            """, rawAss:true, resultProperty:"user-data/native-quality-result", beforeScript:NativeAudioProbe);
        Assert.Equal("true:true", output);
    }

    [Theory]
    [InlineData("pointer")]
    [InlineData("controller")]
    public void NativeQualityOpensScopedHostWithoutLegacyOverlayOrPlaybackIntent(string route)
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: $$"""
            native_probe_time = 10
            local s = osc_test_state
            s.osc_disabled, s.pause = false, true
            s.visible, s.current_alpha, s.target_alpha = true, 1, 1
            native_handlers['osc-set-quality-info']('{"versions":[{"file_id":41,"label":"1080p"},{"file_id":71,"label":"4K"}],"active_file_id":41,"active_quality":"auto","qualities":[{"id":"auto","label":"Auto"},{"id":"720p","label":"720p"}]}')
            local scope = native_handlers['osc-native-quality-scope']
            if not scope then mp.set_property('user-data/native-quality-result','unsupported'); return end
            scope('11111111111111111111111111111111')
            osc_test_layout()
            if '{{route}}' == 'pointer' then
                local r = assert(s.layout.btn_quality)
                native_handlers['osc-mouse-down'](tostring(r.cx), tostring(r.cy))
            else
                s.controller_focus_name = 'btn_quality'; osc_test_activate()
            end
            local request = native_requests[1]
            local scoped = request and request[3] == '11111111111111111111111111111111'
                and tonumber(request[4]) > 0 and tonumber(request[7]) > 0
            mp.set_property('user-data/native-quality-result', tostring(#native_requests)..':'..tostring(s.quality_menu_visible)..':'..tostring(scoped)..':'..tostring(#native_intents)..':'..tostring(s.pause))
            """, rawAss: true, resultProperty: "user-data/native-quality-result",
            beforeScript: NativeAudioProbe.Replace("== 'silo-native-audio-open'", "== 'silo-native-quality-open'"));
        Assert.Equal("1:false:true:0:true", output);
    }

    [Theory]
    [InlineData("keyboard")]
    [InlineData("wheel")]
    public void CompactLegacyListCanSelectTheLastTierBelowWrappedSources(string route)
    {
        var output = CaptureStats(640, 360, 640, 360, false, setup: $$"""
            local s = osc_test_state
            s.osc_disabled, s.quality_menu_visible = false, true
            local versions = {}
            for i=1,6 do versions[i] = {file_id=i,label='Extended Cut · 2160p HEVC HDR · Part '..i} end
            s.quality_info = {versions=versions,active_file_id=1,qualities={ {id='auto'}, {id='1080p'}, {id='720p'} } }
            local selected
            local command = mp.commandv
            mp.commandv = function(...)
                local action, name, id = ...
                if action == 'script-message' and name == 'silo-quality-select' then selected = id; return end
                return command(...)
            end
            local function visible()
                local items = s.quality_menu_items
                for _,item in ipairs(items) do
                    assert(item.y >= 10 and item.h > 0 and item.y + item.h <= 350, 'hit outside viewport')
                end
                return items[#items]
            end
            osc_test_render_quality()
            assert(visible().tier_id ~= '720p' and s.quality_menu_items[1].file_id == 1)
            if '{{route}}' == 'keyboard' then
                for i=1,9 do native_keys['silo-vol-down']() end
                assert(s.keyboard_menu_index == 9 and visible().tier_id == '720p')
                native_keys['silo-menu-home']()
                assert(s.quality_menu_items[1].file_id == 1)
                native_keys['silo-menu-end']()
                assert(visible().tier_id == '720p' and s.quality_menu_items[1].file_id ~= 1)
                native_keys['silo-menu-activate']()
            else
                for i=1,20 do native_keys['silo-osc-wheel-down'](); visible() end
                assert(visible().tier_id == '720p' and s.quality_menu_items[1].file_id ~= 1)
                for i=1,20 do native_keys['silo-osc-wheel-up']() end
                assert(s.quality_menu_items[1].file_id == 1)
                for i=1,20 do native_keys['silo-osc-wheel-down']() end
                local last = visible()
                s.mouse_x, s.mouse_y = last.x + last.w/2, last.y + last.h/2
                osc_test_mouse_down()
            end
            mp.set_property('user-data/native-quality-result', tostring(selected)..':'..tostring(#native_intents))
            """, rawAss: true, windowWidth: 640, windowHeight: 360, resultProperty: "user-data/native-quality-result", beforeScript: NativeAudioProbe);
        Assert.Equal("720p:0", output);
    }

    [Fact]
    public void WideUnbrokenSourceNamesFitBesideMeasuredStatusAtTheDrawnWeight()
    {
        var output = CaptureStats(1280, 720, 1280, 720, false, setup: """
            local s = osc_test_state
            s.strong_text, s.quality_menu_visible = true, true
            local word = string.rep('W',25)
            s.quality_info = {active_file_id=1,requested_file_id=2,qualities={},versions={
                {file_id=1,label=word},{file_id=2,label=word},{file_id=3,label=word}}}
            -- The headless probe has no font metrics. Model wide glyphs and a heavier active row.
            s.live_tv.measure = function(text,size,bold,weight)
                if text:match('^W+$') then return #text * (weight == 700 and 18 or 15) end
                return weight == 600 and 64 or 0
            end
            osc_test_render_quality()
            local counts = {}
            for i,row in ipairs(s.quality_menu_rows) do
                local width = i == 1 and 18 or 15
                local room = i == 3 and 228 or 156
                assert(table.concat(row.lines) == word, 'lost source characters')
                for _,line in ipairs(row.lines) do
                    assert(#line * width <= room and s.quality_menu_overlay.data:find(line,1,true), 'line overflow')
                end
                counts[i] = #row.lines
            end
            mp.set_property('user-data/native-quality-result', table.concat(counts,':'))
            """, rawAss: true, windowWidth: 1280, windowHeight: 720, resultProperty: "user-data/native-quality-result", beforeScript: NativeAudioProbe);
        Assert.Equal("4:3:2", output);
    }

    [Fact]
    public void LegacySourceListWrapsALongNameAndKeepsItsPartNumber()
    {
        var output = CaptureStats(1920, 1080, 1920, 1080, false, setup: """
            local s=osc_test_state
            osc_test_layout()
            s.quality_info={qualities={{id='auto',label='Auto'}},active_file_id=41,versions={
                {file_id=41,label='Extended Cut · 2160p HEVC HDR · Part 1'},
                {file_id=71,label='Extended Cut · 2160p HEVC HDR · Part 2'},
                {file_id=72,label='1080p HEVC'}}}
            s.quality_menu_visible=true
            osc_test_render_quality()
            local items=s.quality_menu_items
            local data=s.quality_menu_overlay.data
            local parts=select(2,data:gsub('Part',''))
            local cut=data:find('...',1,true)~=nil
            local taller=items[1].h>items[3].h and items[2].h>items[3].h
            local stacked=items[2].y==items[1].y+items[1].h and items[3].y==items[2].y+items[2].h
            mp.set_property('user-data/native-quality-result',tostring(parts)..':'..tostring(cut)..':'..tostring(taller)..':'..tostring(stacked))
            """, rawAss:true, resultProperty:"user-data/native-quality-result", beforeScript:NativeAudioProbe);
        Assert.Equal("2:false:true:true", output);
    }
}
