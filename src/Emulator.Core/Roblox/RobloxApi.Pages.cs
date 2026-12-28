using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// <c>UIPageLayout</c>: which page is showing, and turning to another.
/// </summary>
/// <remarks>
/// Measured in a Studio playtest with three 300-pixel pages, TweenTime 0.4 and Circular:
/// <list type="bullet">
/// <item><c>CurrentPage</c> is the first page from the start and changes the moment
/// <c>Next</c> is called; the pages then ease over TweenTime with the layout's EasingStyle and
/// EasingDirection, Back and Out by default, so 0.2 s in they had overshot to -325.3. Every
/// page keeps its place relative to the others: one offset moves.</item>
/// <item>Next from the last page goes on to the first when Circular, and does nothing when
/// not; Previous likewise. JumpTo and JumpToIndex go straight to a page.</item>
/// <item>Events, in order: <c>CurrentPage</c>'s change, <c>PageEnter</c> for the new page,
/// <c>PageLeave</c> for the old, <c>PageEnter</c> for any other page that comes into view on
/// the way (the overshoot brings the far page in), then <c>Stopped</c> with the new page,
/// then <c>PageLeave</c> for the pages that only passed through.</item>
/// </list>
/// </remarks>
public sealed partial class RobloxApi
{
    private sealed class PageState
    {
        public double Position;

        public RobloxInstance? Current, Old;

        public double From, To, Started, Seconds;

        public string Style = "Back", Direction = "Out";

        public bool Turning;

        /// <summary>Pages other than the two a turn is between that came into view during it.</summary>
        public HashSet<RobloxInstance> Passing { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private readonly Dictionary<RobloxInstance, PageState> _pageStates = new(ReferenceEqualityComparer.Instance);

    private int _pageMethodsRef = -1;

    private static bool IsPageMethod(RobloxInstance self, string key) =>
        key is "Next" or "Previous" or "JumpTo" or "JumpToIndex" && self.ClassName == "UIPageLayout";

    /// <summary>Built once, so that a hook on one layout's Next is a hook on every layout's (landmine 20).</summary>
    private void InstallPageMethods(Lua L)
    {
        L.CreateTable(0, 4);

        L.SetHostFunction(-1, "Next", lua => StepPage(lua, _bridge.CheckInstance(lua, 1), 1));
        L.SetHostFunction(-1, "Previous", lua => StepPage(lua, _bridge.CheckInstance(lua, 1), -1));

        L.SetHostFunction(-1, "JumpTo", lua =>
        {
            RobloxInstance layout = _bridge.CheckInstance(lua, 1);
            RobloxInstance page = _bridge.CheckInstance(lua, 2);
            int index = PagesOf(lua, layout).IndexOf(page);

            if (index < 0)
                return lua.RaiseError($"{page.Name} is not one of {layout.Name}'s pages");

            JumpTo(lua, layout, index);
            return 0;
        });

        L.SetHostFunction(-1, "JumpToIndex", lua =>
        {
            RobloxInstance layout = _bridge.CheckInstance(lua, 1);
            int index = (int)lua.CheckNumber(2);

            if (index < 0 || index >= PagesOf(lua, layout).Count)
                return lua.RaiseError($"{index} is not the index of one of {layout.Name}'s pages");

            JumpTo(lua, layout, index);
            return 0;
        });

        _pageMethodsRef = L.Ref(-1);
        L.Pop();
    }

    private bool PushPageProperty(Lua L, RobloxInstance self, string key)
    {
        if (key != "CurrentPage" || self.ClassName != "UIPageLayout")
            return false;

        _bridge.PushValue(L, CurrentPageOf(L, self));
        return true;
    }

    /// <summary>The pages in the order the layout puts them, as GuiLayout sorts them.</summary>
    private List<RobloxInstance> PagesOf(Lua L, RobloxInstance layout)
    {
        if (layout.Parent is not { } parent)
            return [];

        IEnumerable<RobloxInstance> pages = parent.Children.Where(child => child.IsA("GuiObject") && ReadBoolean(child, "Visible", true));

        return ReadEnum(L, layout, "SortOrder") == "LayoutOrder"
            ? [.. pages.OrderBy(page => ReadNumber(page, "LayoutOrder"))]
            : [.. pages.OrderBy(page => page.Name, StringComparer.Ordinal)];
    }

    private RobloxInstance? CurrentPageOf(Lua L, RobloxInstance layout)
    {
        List<RobloxInstance> pages = PagesOf(L, layout);

        if (_pageStates.TryGetValue(layout, out PageState? state) && state.Current is { } current && pages.Contains(current))
            return current;

        return pages.Count > 0 ? pages[0] : null;
    }

    /// <summary>Where the layout is, in pages from the first: what GuiLayout places them by.</summary>
    private double PagePosition(Lua L, RobloxInstance layout)
    {
        if (!_pageStates.TryGetValue(layout, out PageState? state))
            return 0;

        if (state.Turning)
            return state.Position;

        // A page added or taken away since: stay on the one that is showing.
        int index = state.Current is { } current ? PagesOf(L, layout).IndexOf(current) : -1;
        return index >= 0 ? index : 0;
    }

    private int StepPage(Lua L, RobloxInstance layout, int direction)
    {
        List<RobloxInstance> pages = PagesOf(L, layout);

        if (pages.Count == 0 || CurrentPageOf(L, layout) is not { } current)
            return 0;

        int index = pages.IndexOf(current) + direction;

        // Measured: Circular goes on round, and without it there is nothing past either end.
        if ((index < 0 || index >= pages.Count) && !ReadBoolean(layout, "Circular", false))
            return 0;

        // From where the last turn was going, so that a second Next during one goes one further.
        double aimed = _pageStates.TryGetValue(layout, out PageState? state) && state.Turning
            ? state.To
            : PagePosition(L, layout);

        TurnTo(L, layout, Math.Round(aimed) + direction, pages[((index % pages.Count) + pages.Count) % pages.Count]);
        return 0;
    }

    /// <summary>Straight to a page, by the way that is nearest from where the layout is.</summary>
    private void JumpTo(Lua L, RobloxInstance layout, int index)
    {
        List<RobloxInstance> pages = PagesOf(L, layout);
        double from = PagePosition(L, layout);
        TurnTo(L, layout, index + (pages.Count * Math.Round((from - index) / pages.Count)), pages[index]);
    }

    /// <param name="to">Where the turn ends, in pages from the first, which a circular turn may take past either end.</param>
    private void TurnTo(Lua L, RobloxInstance layout, double to, RobloxInstance target)
    {
        RobloxInstance? old = CurrentPageOf(L, layout);

        if (!_pageStates.TryGetValue(layout, out PageState? state))
            _pageStates[layout] = state = new PageState();

        double from = PagePosition(L, layout);

        state.Old = old;
        state.Current = target;
        state.From = from;
        state.To = to;
        state.Started = Lua.Clock();
        state.Seconds = ReadBoolean(layout, "Animated", true) ? Math.Max(0, ReadNumber(layout, "TweenTime")) : 0;
        state.Style = ReadEnum(L, layout, "EasingStyle");
        state.Direction = ReadEnum(L, layout, "EasingDirection");
        state.Position = from;
        state.Turning = true;
        state.Passing.Clear();

        _layoutStale = true;

        if (target == old)
            return;

        layout.RaiseChanged("CurrentPage");
        Raise(L, layout, "PageEnter", inline: false, target);

        if (old is not null)
            Raise(L, layout, "PageLeave", inline: false, old);
    }

    /// <summary>Moves every turning layout on. True while one still is, so the pump comes round.</summary>
    private bool StepPages(Lua L)
    {
        if (_pageStates.Count == 0)
            return false;

        bool turning = false;
        double now = Lua.Clock();

        foreach ((RobloxInstance layout, PageState state) in _pageStates.ToArray())
        {
            if (layout.IsDestroyed)
            {
                _pageStates.Remove(layout);
                continue;
            }

            if (!state.Turning)
                continue;

            List<RobloxInstance> pages = PagesOf(L, layout);
            double progress = state.Seconds > 0 ? Math.Clamp((now - state.Started) / state.Seconds, 0, 1) : 1;
            double eased = progress >= 1 ? 1 : TweenEasing.Evaluate(progress, state.Style, state.Direction);

            state.Position = state.From + ((state.To - state.From) * eased);
            _layoutStale = true;

            foreach (RobloxInstance page in pages)
            {
                if (page != state.Current && page != state.Old && IsShowingPage(page) && state.Passing.Add(page))
                    Raise(L, layout, "PageEnter", inline: false, page);
            }

            if (progress < 1)
            {
                turning = true;
                continue;
            }

            state.Turning = false;
            state.Position = pages.Count > 0 ? ((state.To % pages.Count) + pages.Count) % pages.Count : 0;

            if (state.Current is { } current)
                Raise(L, layout, "Stopped", inline: false, current);

            foreach (RobloxInstance page in state.Passing)
                Raise(L, layout, "PageLeave", inline: false, page);

            state.Passing.Clear();
        }

        return turning;
    }

    /// <summary>Whether a page overlaps its container, by the last layout.</summary>
    private bool IsShowingPage(RobloxInstance page) =>
        page.Parent is { } parent &&
        _guiRects.TryGetValue(page, out GuiRect? at) && _guiRects.TryGetValue(parent, out GuiRect? frame) &&
        at.Position.X < frame.Position.X + frame.Size.X && at.Position.X + at.Size.X > frame.Position.X &&
        at.Position.Y < frame.Position.Y + frame.Size.Y && at.Position.Y + at.Size.Y > frame.Position.Y;
}
