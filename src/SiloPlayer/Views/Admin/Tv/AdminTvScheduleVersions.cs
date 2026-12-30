using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Windows.System;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Section = SiloPlayer.Core.Services.Admin.AdminTvScheduleController;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>Which movies and episodes play by the versions they have, and what the choice does (WebUI <c>ChannelVersionsField.tsx</c>).</summary>
internal sealed class AdminTvScheduleVersions
{
    /// <summary>A radio drawn as a small button: filled when chosen, outlined otherwise.</summary>
    private static readonly Lazy<ControlTemplate> Shape = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="RadioButton">
            <Grid x:Name="Root" Background="Transparent">
                <VisualStateManager.VisualStateGroups>
                    <VisualStateGroup x:Name="CommonStates">
                        <VisualState x:Name="Normal"/>
                        <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="Hover.Opacity" Value="0.6"/></VisualState.Setters></VisualState>
                        <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="Hover.Opacity" Value="0.6"/></VisualState.Setters></VisualState>
                        <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="Root.Opacity" Value="0.5"/></VisualState.Setters></VisualState>
                    </VisualStateGroup>
                    <VisualStateGroup x:Name="CheckStates">
                        <VisualState x:Name="Unchecked"/>
                        <VisualState x:Name="Indeterminate"/>
                        <VisualState x:Name="Checked"><VisualState.Setters>
                            <Setter Target="Chosen.Opacity" Value="1"/>
                            <Setter Target="Label.Foreground" Value="{StaticResource AccentForegroundBrush}"/>
                        </VisualState.Setters></VisualState>
                    </VisualStateGroup>
                </VisualStateManager.VisualStateGroups>
                <Border x:Name="Hover" Background="{StaticResource AccentBackgroundBrush}" CornerRadius="{TemplateBinding CornerRadius}" Opacity="0"/>
                <Border BorderBrush="{StaticResource BorderBrush}" BorderThickness="1" CornerRadius="{TemplateBinding CornerRadius}"/>
                <Border x:Name="Chosen" Background="{StaticResource AccentBrush}" CornerRadius="{TemplateBinding CornerRadius}" Opacity="0"/>
                <ContentPresenter x:Name="Label" Content="{TemplateBinding Content}" Margin="{TemplateBinding Padding}" FontSize="14" FontWeight="Medium"
                                  HorizontalAlignment="Center" VerticalAlignment="Center" Foreground="{StaticResource PrimaryTextBrush}"/>
            </Grid>
        </ControlTemplate>
        """));

    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [AdminTvScheduleDraft.AnyVersion] = "any", [AdminTvScheduleDraft.Skip4KOnly] = "skip4k", [AdminTvScheduleDraft.Has4K] = "has4k",
    };

    private readonly Section _section;
    private readonly List<(string Value, RadioButton Button)> _choices = [];
    private readonly TextBlock _help = Kit.Named(Kit.Text("", 13, muted: true), "TvScheduleVersionsHelp");
    private readonly TextBlock _problem = AdminTvScheduleUi.Problem("TvScheduleVersionsError");
    private bool _writing;

    internal StackPanel Root { get; } = new() { Spacing = 8 };

    internal AdminTvScheduleVersions(Section section, AdminTvScheduleTouch touch)
    {
        _section = section;
        var title = Text.T("builder.versions.title");
        var row = Kit.Named(new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 }, "TvScheduleVersions", title);
        // Groups of radios reach over a whole window: this one has a name of its own.
        var group = "TvScheduleVersions" + Guid.NewGuid().ToString("N");
        foreach (var value in AdminTvScheduleDraft.VersionChoices)
        {
            var name = Text.T("builder.versions." + Names[value]);
            var button = Kit.Named(new RadioButton
            {
                Template = Shape.Value, GroupName = group, Content = name, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new(12, 0, 12, 0), CornerRadius = new(8), UseSystemFocusVisuals = true,
            }, "TvScheduleVersions_" + value, name);
            AutomationProperties.SetHelpText(button, Text.T("builder.versions." + Names[value] + "Help"));
            button.Checked += (_, _) => { if (!_writing) section.SetVersions(value); };
            button.Click += (_, _) =>
            {
                button.IsTabStop = true;
                button.Focus(FocusState.Pointer);
            };
            touch.Add(button);
            _choices.Add((value, button));
            row.Children.Add(button);
        }
        row.PreviewKeyDown += (_, args) =>
        {
            var step = args.Key switch { VirtualKey.Right or VirtualKey.Down => 1, VirtualKey.Left or VirtualKey.Up => -1, _ => 0 };
            var at = _choices.FindIndex(choice => ReferenceEquals(choice.Button, args.OriginalSource));
            if (step == 0 || at < 0) return;
            args.Handled = true;
            // The window's reading direction turns Left and Right around, as it does the row.
            if (row.FlowDirection == FlowDirection.RightToLeft && args.Key is VirtualKey.Left or VirtualKey.Right) step = -step;
            var next = _choices[(at + step + _choices.Count) % _choices.Count].Button;
            next.IsTabStop = true;
            next.Focus(FocusState.Keyboard);
            next.IsChecked = true;
        };
        AutomationProperties.SetLiveSetting(_help, AutomationLiveSetting.Polite);
        Root.Children.Add(AdminTvScheduleUi.Heading(title, 14, AutomationHeadingLevel.Level3));
        Root.Children.Add(row);
        Root.Children.Add(_help);
        Root.Children.Add(_problem);
    }

    internal void Draw()
    {
        var versions = _section.Rule.Versions;
        _writing = true;
        try
        {
            foreach (var (value, button) in _choices)
            {
                var chosen = value == versions;
                if (button.IsChecked != chosen) button.IsChecked = chosen;
                // Tab reaches the one that is chosen; the arrow keys go on from there.
                button.IsTabStop = chosen || !Names.ContainsKey(versions);
            }
        }
        finally { _writing = false; }
        // A choice this build does not know stays as it was stored, with nothing marked.
        AdminSettingsUi.UpdateLiveText(_help, Names.TryGetValue(versions, out var name) ? Text.T("builder.versions." + name + "Help") : "");
        AdminTvScheduleUi.Say(_problem, _section.VersionsRefusal);
    }
}
