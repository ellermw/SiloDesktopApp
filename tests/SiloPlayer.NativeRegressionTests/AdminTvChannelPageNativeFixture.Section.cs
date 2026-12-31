using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

/// <summary>
/// Stands in for what a virtual channel plays, which another part of the app registers. The seam is internal to the app, so it is met by proxies: a
/// factory, and a section with one box in place of the real one's fields.
/// </summary>
internal static partial class AdminTvChannelPageNativeFixture
{
    /// <summary>The section made last.</summary>
    private static SectionProxy Section = null!;

    public class SectionFactoryProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var made = Create(method!.ReturnType, typeof(SectionProxy));
            (Section = (SectionProxy)made).Begin(args![0]!);
            return made;
        }
    }

    public class SectionProxy : DispatchProxy
    {
        private readonly TextBox _picks = new() { Width = 420, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBlock _refusal = new() { Foreground = new SolidColorBrush(Microsoft.UI.Colors.Salmon), TextWrapping = TextWrapping.Wrap };
        private string? _stored, _draft;
        private Action? _changed;

        internal StackPanel Root { get; } = new() { Spacing = 20 };
        internal string? ChannelId { get; private set; }
        internal string? Preset { get; private set; }
        internal bool Airing { get; private set; }
        internal bool Busy { get; private set; }
        internal bool Disposed { get; private set; }
        internal int Adopted { get; private set; }
        internal List<string> Told { get; } = [];
        internal IReadOnlyDictionary<string, string> Refusals { get; private set; } = new Dictionary<string, string>();
        internal bool HasFocus => _picks.FocusState != FocusState.Unfocused;

        internal void Begin(object context)
        {
            (ChannelId, Preset, Airing) = (Property(context, "ChannelId") as string, Property(context, "Preset") as string, (bool)Property(context, "Airing")!);
            _stored = _draft = (Property(context, "StoredRule") as JsonObject)?.ToJsonString();
            AutomationProperties.SetAutomationId(Root, "FixtureSection");
            AutomationProperties.SetAutomationId(_picks, "FixtureSectionPicks");
            Border Panel(string heading, double height, params UIElement[] content)
            {
                var stack = new StackPanel { Spacing = 10, Children = { new TextBlock { Text = heading, FontSize = 16 } } };
                foreach (var part in content) stack.Children.Add(part);
                return new() { Child = stack, Height = height, Padding = new(20), CornerRadius = new(16), BorderThickness = new(1), BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.DimGray) };
            }
            Root.Children.Add(Panel("Stand-in: Preview", 150));
            Root.Children.Add(Panel("Stand-in: What plays", 160, _picks, _refusal));
            Write();
        }

        /// <summary>What the administrator chooses in the section.</summary>
        internal void Choose(string? rule)
        {
            _draft = rule == null ? null : JsonNode.Parse(rule)!.ToJsonString();
            Write();
            _changed?.Invoke();
        }

        private void Write() => _picks.Text = _draft ?? "";

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Root": return Root;
                case "add_Changed": _changed += (Action?)args![0]; return null;
                case "remove_Changed": _changed -= (Action?)args![0]; return null;
                case "get_Dirty": return _draft != _stored;
                case "get_Touched": return _draft != null;
                case "get_SelectsNothing": return _draft == null;
                case "get_PendingLibraries": return null;
                case "get_AllLibrariesGone": return false;
                case "get_OrderUnavailable": return false;
                case "WriteBody": return _draft == null ? null : JsonNode.Parse(_draft)!.AsObject();
                case "Adopt":
                    (ChannelId, Airing) = ((string)args![0]!, (bool)args[2]!);
                    _stored = _draft = (args[1] as JsonObject)?.ToJsonString();
                    Adopted++;
                    Write();
                    return null;
                case "Discard": _draft = _stored; Write(); return null;
                case "Rebase":
                    var (latest, dirty, was) = ((args![0] as JsonObject)?.ToJsonString(), _draft != _stored, _stored);
                    _stored = latest;
                    if (!dirty) _draft = latest;
                    Write();
                    string[] rules = ["Rules"], none = [];
                    return Activator.CreateInstance(method.ReturnType, !dirty && was != latest ? rules : none, dirty ? rules : none, dirty && was != latest ? rules : none);
                case "ShowChannel": Told.Add(args![0]!.ToString()!); return null;
                case "FormatTime": return ((DateTimeOffset)args![0]!).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                case "ShowRefusals":
                    Refusals = (IReadOnlyDictionary<string, string>)args![0]!;
                    _refusal.Text = string.Join(" ", Refusals.Values);
                    return null;
                case "SetBusy": Busy = (bool)args![0]!; _picks.IsEnabled = !Busy; return null;
                // Only the genre is left to choose by its preset; without one the page starts at the name.
                case "FocusStart": return Preset == "genre" && _picks.Focus(FocusState.Keyboard);
                case "FocusSources":
                case "FocusLibraries": _picks.Focus(FocusState.Keyboard); return null;
                case "Dispose": Disposed = true; return null;
                default: throw new NotSupportedException(method.Name);
            }
        }
    }
}
