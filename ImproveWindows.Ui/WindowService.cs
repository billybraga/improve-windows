using System.Diagnostics;
using System.Diagnostics.Contracts;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using ImproveWindows.Core.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;
using Point = System.Drawing.Point;

namespace ImproveWindows.Ui;

internal sealed class WindowService : AppService
{
    private const string TeamsWindowName = "Microsoft Teams";
    private const float TopRatio = 0.45f;
    private const float TeamsThumbnailLeftRatio = 800f / 3840;
    private const float TeamsThumbnailTopRatio = 100f / 2160;
    private const int UhdScreenWidth = 3840;

    // Visible edges of the Apollo Orchestrator window outside meetings, measured on a UHD screen
    private const float ApolloLeftRatio = 961f / UhdScreenWidth;
    private const float ApolloRightRatio = 3436f / UhdScreenWidth;
    private static int ScreenWidth { get; set; } = 2560;
    private static int ScreenHeight { get; set; } = 1440;
    private static int FreeScreenHeight { get; set; } = 1392;
    private static int WindowPadding { get; set; } = 7;
    private static int FullWindowHeight => FreeScreenHeight + WindowPadding;
    private static int HalvedWindowWidth => (ScreenWidth / 2) + (WindowPadding * 2);
    private static int FullWindowWidth => ScreenWidth + (WindowPadding * 2);
    private static int NativelySnappedWindowHeight => FreeScreenHeight / 2 + WindowPadding;
    private const int TeamsShareWindowStatusBarPadding = 36;
    private const int TeamsShareWindowToolbarPadding = 68;
    private const int TeamsShareWindowBottomPadding = 15;
    private const double IsAboutThresholdRatioPrecise = 0.001;
    private const double IsAboutThresholdRatioLoose = 0.005;

    private static readonly TimeSpan MaxWaitForName = TimeSpan.FromSeconds(5);

    private (Task Task, CancellationTokenSource CancellationTokenSource)? _teamsMeeting;
    private MeetingState _meetingState;
    private bool _meetingWindowShareActive;
    private readonly Dictionary<string, HashSet<string>> _elementFindingCache = [];
    private CancellationTokenSource? _layoutDuringMeetingCts;
    private Task? _layoutDuringMeetingTask;
    private AutomationElement? _teamsMainWindow;
    private HWND? _teamsMeetingWindowHandle;
    private HWND? _teamsThumbnailHandle;
    private readonly object _lock = new();
    private AutomationElement.AutomationElementInformation? _movingWindow;
    private AutomationElement? _firstApolloWindow;
    private readonly IReadOnlyCollection<(string PartialName, Func<AutomationElement, CancellationToken, Task> Update)> _knownWindows;

    private enum MeetingState
    {
        None,
        Window,
        Thumbnail,
    }

    // In the order they're handled when the service starts during a meeting
    private enum TeamsWindowKind
    {
        Main,
        Meeting,
        Share,
        Thumbnail,
    }

    public WindowService()
    {
        _knownWindows =
        [
            (TeamsWindowName, Update: HandleTeamsWindowOpeningAsync),
            ("Improve Windows", (a, _) =>
            {
                PutWindowInHorizontalHalf(a, top: false, WindowPosInsertAfter.None);
                return Task.CompletedTask;
            }),
            ("Mail", (a, _) =>
            {
                PutWindowInQuadrant(a, true, false, WindowPosInsertAfter.None);
                return Task.CompletedTask;
            }),
            ("Calendar", (a, _) =>
            {
                PutWindowInQuadrant(a, true, true, WindowPosInsertAfter.None);
                return Task.CompletedTask;
            }),
            ("YouTube Music", (a, _) =>
            {
                PutWindowInQuadrant(a, false, true, WindowPosInsertAfter.None);
                return Task.CompletedTask;
            }),
        ];
    }

    protected override async Task StartAsync(CancellationToken cancellationToken)
    {
        LoadScreenMetrics();

        try
        {
            Automation.AddAutomationEventHandler(
                WindowPattern.WindowOpenedEvent,
                AutomationElement.RootElement,
                TreeScope.Children,
                (sender, _) =>
                {
                    if (sender is not AutomationElement automationElement)
                    {
                        return;
                    }

                    bool isAlreadyMoving;
                    lock (_lock)
                    {
                        isAlreadyMoving = _movingWindow?.NativeWindowHandle == automationElement.Current.NativeWindowHandle;
                    }

                    if (isAlreadyMoving)
                    {
                        LogInfo($"Skipped handling opening window because it's being moving: {automationElement.Current.Name}");
                        return;
                    }

                    LogInfo($"Window opened: {automationElement.Current.Name}");
                    using var handleWindowTask = HandleWindowAsync(automationElement, true, WindowPosInsertAfter.None, cancellationToken);
                    handleWindowTask
                        .GetAwaiter()
                        .GetResult();
                }
            );

            await Task.Run(
                async () =>
                {
                    try
                    {
                        var currentWindows = AutomationElement
                            .RootElement
                            .FindAll(
                                TreeScope.Children,
                                new OrCondition(
                                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
                                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane)
                                )
                            );

                        var windows = currentWindows.OfType<AutomationElement>().ToArray();
                        var teamsWindows = windows
                            .Where(x => TryGetName(x)?.Contains(TeamsWindowName, StringComparison.Ordinal) == true)
                            .ToArray();

                        // When starting during a meeting, the Teams windows are handled one by one in an order where each step
                        // sees the state the previous ones set: the meeting needs the main window known,
                        // and the share window and compact view need the meeting started
                        foreach (var (teamsWindow, kind) in teamsWindows
                                     .Select(x => (Window: x, Kind: ClassifyTeamsWindow(x)))
                                     .OrderBy(x => x.Kind))
                        {
                            try
                            {
                                LogInfo($"Found Teams {kind} window: {teamsWindow.Current.Name}");
                                await HandleTeamsWindowAsync(teamsWindow, kind, cancellationToken);
                            }
                            catch (ElementNotAvailableException)
                            {
                            }
                        }

                        var tasks = windows
                            .Except(teamsWindows)
                            .Select(x => HandleWindowAsync(x, true, WindowPosInsertAfter.None, cancellationToken))
                            .ToArray();

                        await Task.WhenAll(tasks);
                    }
                    catch (Exception e)
                    {
                        LogError(e);
                    }
                },
                cancellationToken
            );

            SetStatus("Started");

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(1000, cancellationToken);
            }

            if (_layoutDuringMeetingTask != null)
            {
                await _layoutDuringMeetingTask;
            }
        }
        finally
        {
            Automation.RemoveAllEventHandlers();

            _elementFindingCache.Clear();
            _layoutDuringMeetingCts = null;
            _layoutDuringMeetingTask = null;
            _meetingState = MeetingState.None;
            _teamsMainWindow = null;
            _teamsMeetingWindowHandle = null;
            _teamsThumbnailHandle = null;
            _firstApolloWindow = null;
            _meetingWindowShareActive = false;
            _teamsMeeting = null;
        }
    }

    private void LoadScreenMetrics()
    {
        var monitor = PInvoke.MonitorFromPoint(new Point(0, 0), MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY);
        var monitorInfo = new MONITORINFO { cbSize = (uint) Marshal.SizeOf<MONITORINFO>() };

        if (!PInvoke.GetMonitorInfo(monitor, ref monitorInfo))
        {
            LogError(new InvalidOperationException("Error getting primary monitor info, keeping previous screen metrics"));
            return;
        }

        ScreenWidth = monitorInfo.rcMonitor.Width;
        ScreenHeight = monitorInfo.rcMonitor.Height;
        FreeScreenHeight = monitorInfo.rcWork.Height;

        // Invisible resize border Windows adds around normal windows
        WindowPadding = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXSIZEFRAME)
            + PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXPADDEDBORDER)
            - PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXBORDER);

        LogInfo($"Screen {ScreenWidth}x{ScreenHeight}, free height {FreeScreenHeight}, window padding {WindowPadding}");
    }

    private async Task HandleWindowAsync(AutomationElement automationElement, bool moveKnownWindows, WindowPosInsertAfter windowPosInsertAfter,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await WaitForNameAsync(automationElement, cancellationToken);

            if (result is null)
            {
                LogInfo("Skipped window with no name");
                return;
            }

            var (name, process) = result.Value;

            if (name.StartsWith("Outlook", StringComparison.InvariantCulture) && !name.Contains("Mail") && !name.Contains("Calendar"))
            {
                name = await WaitForDifferentNameAsync(name, automationElement, cancellationToken)
                    ?? name;
            }

            var knownWindowNullable = _knownWindows.FirstOrDefault(x => name.Contains(x.PartialName));

            if (knownWindowNullable != default)
            {
                if (!moveKnownWindows)
                {
                    LogInfo($"Skipped known window {name}");
                    return;
                }

                await knownWindowNullable.Update(automationElement, cancellationToken);
                return;
            }

            // Wherever it is (maximized included), like Claude docked right
            if (IsApolloWindow(name, process))
            {
                if (!ClaimFirstApolloWindow(automationElement))
                {
                    LogInfo($"Skipped Apollo window that isn't the first one: {name}");
                    return;
                }

                if (_meetingState == MeetingState.Window)
                {
                    PutWindowInQuadrant(automationElement, left: false, top: false, windowPosInsertAfter);
                }
                else
                {
                    PutApolloWindowOutsideMeetings(automationElement, windowPosInsertAfter);
                }

                return;
            }

            if (_meetingState == MeetingState.Window && ShouldPutToLowerHalfInMeetings(automationElement, name, process))
            {
                PutWindowInHorizontalHalf(automationElement, false, windowPosInsertAfter, loose: true);
                return;
            }

            // Docked to a side at full height: the top quadrants are for the meeting, so go to the bottom quadrant of that side
            if (_meetingState == MeetingState.Window && GetDockedFullHeightSide(automationElement, name) is { } dockedLeft)
            {
                PutWindowInQuadrant(automationElement, dockedLeft, top: false, windowPosInsertAfter);
                return;
            }

            if (_meetingState is MeetingState.Thumbnail or MeetingState.None && ShouldBeFullScreen(automationElement, name, process))
            {
                MaximizeWindow(automationElement);
                return;
            }

            // Back to full height after the meeting (or in compact view)
            if (_meetingState is MeetingState.Thumbnail or MeetingState.None && GetBottomQuadrantSide(automationElement, name) is { } quadrantLeft)
            {
                PutWindowInVerticalHalf(automationElement, quadrantLeft, windowPosInsertAfter);
                return;
            }

            LogInfo($"Skipped window {name}");
        }
        catch (ElementNotAvailableException)
        {
        }
        catch (OperationCanceledException)
        {
            // A newer meeting layout replaced this one
        }
        catch (Exception e)
        {
            LogError(e);
        }
    }

    //
    //
    //         if (_meetingState == MeetingState.Window && ShouldPutToLowerHalfInMeetings(automationElement, process))
    //         {
    //             PutWindowInHorizontalHalf(automationElement, false, windowPosInsertAfter);
    //             return;
    //         }
    //
    //         if (_meetingState is MeetingState.Thumbnail or MeetingState.None && ShouldBeFullScreen(automationElement, process))
    //         {
    //             MaximizeWindow(automationElement);
    //             return;
    //         }
    //
    //         // LogInfo($"Skipped window {name}");
    //     }
    //     catch (ElementNotAvailableException)
    //     {
    //     }
    //     catch (Exception e)
    //     {
    //         LogError(e);
    //     }
    // }

    private static bool ShouldBeFullScreen(AutomationElement automationElement, string name, string process)
    {
        if (name.Contains("(Remote)", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return process.Contains("rider", StringComparison.OrdinalIgnoreCase)
            || (IsClaudeWindow(name, process) && ScreenWidth < UhdScreenWidth)
            || IsAboutSize(automationElement, FullWindowWidth, HalvedWindowHeight(top: false), loose: true);
    }

    private static bool IsClaudeWindow(string name, string process)
    {
        return process.Equals("claude", StringComparison.OrdinalIgnoreCase)
            && name.Equals("Claude", StringComparison.Ordinal);
    }

    /// <summary>
    /// The Apollo Orchestrator app, installed from Chrome or Edge.
    /// </summary>
    private static bool IsApolloWindow(string name, string process)
    {
        return name.StartsWith("Apollo Orchestrator", StringComparison.Ordinal)
            && (process.Equals("chrome", StringComparison.OrdinalIgnoreCase) || process.Equals("msedge", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Only the first Apollo window is laid out, the next ones stay where the user puts them.
    /// The first one hands over its place once closed.
    /// </summary>
    private bool ClaimFirstApolloWindow(AutomationElement automationElement)
    {
        lock (_lock)
        {
            if (_firstApolloWindow is { } first
                && first.Current.NativeWindowHandle != automationElement.Current.NativeWindowHandle
                && IsAlive(first))
            {
                return false;
            }

            _firstApolloWindow = automationElement;
            return true;
        }
    }

    /// <summary>
    /// True for left, false for right, null when not docked to a side at full height.
    /// </summary>
    private static bool? GetDockedFullHeightSide(AutomationElement automationElement, string name)
    {
        return GetSideAt(automationElement, name, top: true, FullWindowHeight);
    }

    /// <summary>
    /// True for left, false for right, null when not in a bottom quadrant.
    /// </summary>
    private static bool? GetBottomQuadrantSide(AutomationElement automationElement, string name)
    {
        return GetSideAt(automationElement, name, top: false, HalvedWindowHeight(top: false));
    }

    private static bool? GetSideAt(AutomationElement automationElement, string name, bool top, int height)
    {
        if (name.Contains("(Remote)", StringComparison.OrdinalIgnoreCase)
            || !IsAboutSize(automationElement, HalvedWindowWidth, height, loose: true))
        {
            return null;
        }

        foreach (var left in (bool[]) [true, false])
        {
            if (IsAboutPosition(automationElement, GetPosX(left), GetPosY(top), loose: true))
            {
                return left;
            }
        }

        return null;
    }

    private static bool ShouldPutToLowerHalfInMeetings(AutomationElement automationElement, string name, string process)
    {
        if (name.Contains("(Remote)", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return process.Contains("rider", StringComparison.OrdinalIgnoreCase)
            || IsMaximized(automationElement)
            || IsAboutSize(automationElement, FullWindowWidth, FullWindowHeight, loose: true);
    }

    private static bool IsMaximized(AutomationElement automationElement)
    {
        return HasVisualState(automationElement, WindowVisualState.Maximized);
    }

    private static bool HasVisualState(AutomationElement automationElement, WindowVisualState state)
    {
        try
        {
            return automationElement.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern)
                && ((WindowPattern) pattern).Current.WindowVisualState == state;
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
    }

    private static bool IsNativelySnapped(AutomationElement automationElement, bool fullWidth, bool top, bool left)
    {
        return IsAboutSize(automationElement, fullWidth ? FullWindowWidth : FullWindowWidth / 2.0, NativelySnappedWindowHeight)
            && IsAboutPosition(automationElement, GetPosX(left), top ? 0 : NativelySnappedWindowHeight);
    }

    private async Task HandleTeamsWindowOpeningAsync(
        AutomationElement automationElement,
        CancellationToken cancellationToken
    )
    {
        await HandleTeamsWindowAsync(automationElement, ClassifyTeamsWindow(automationElement), cancellationToken);
    }

    private async Task HandleTeamsWindowAsync(AutomationElement automationElement, TeamsWindowKind kind, CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case TeamsWindowKind.Main:
                _teamsMainWindow = automationElement;
                LogInfo($"Skipped Teams main window (height {automationElement.Current.BoundingRectangle.Height})");
                break;
            case TeamsWindowKind.Thumbnail:
                HandleTeamsThumbnail(automationElement, automationElement.Current.BoundingRectangle, cancellationToken);
                break;
            case TeamsWindowKind.Share:
                HandleTeamsMeetingShareWindow(automationElement);
                break;
            case TeamsWindowKind.Meeting:
                await HandleTeamsMeetingWindowOpeningAsync(automationElement, cancellationToken);
                break;
        }
    }

    private TeamsWindowKind ClassifyTeamsWindow(AutomationElement automationElement)
    {
        var name = automationElement.Current.Name;
        var size = automationElement.Current.BoundingRectangle;

        if (name.StartsWith("Meeting compact view", StringComparison.Ordinal))
        {
            return TeamsWindowKind.Thumbnail;
        }

        if (name.StartsWith("Shared content", StringComparison.Ordinal))
        {
            return TeamsWindowKind.Share;
        }

        // Before the size check: in compact view the meeting window is minimized, so it's tiny
        if (HasButton(automationElement, "Leave"))
        {
            return TeamsWindowKind.Meeting;
        }

        if (size is { Width: < 500 })
        {
            return TeamsWindowKind.Thumbnail;
        }

        // The size alone isn't enough: during a meeting the main window is in a quadrant

        if (IsAboutSize(automationElement, HalvedWindowWidth, FullWindowHeight) || HasButton(automationElement, "Activity"))
        {
            return TeamsWindowKind.Main;
        }

        // Not loaded yet (e.g. the meeting pre-join screen): guess from the meeting state
        return _meetingState == MeetingState.Window ? TeamsWindowKind.Share : TeamsWindowKind.Meeting;
    }

    private static bool HasButton(AutomationElement automationElement, string name)
    {
        return automationElement.FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.NameProperty, name)
                )
            )
            is not null;
    }

    private async Task HandleTeamsMeetingWindowOpeningAsync(AutomationElement automationElement, CancellationToken cancellationToken)
    {
        LogInfo("Teams meeting opened");

        if (_teamsMeeting.HasValue)
        {
            var teamsMeeting = _teamsMeeting.Value;
            try
            {
                if (!teamsMeeting.CancellationTokenSource.IsCancellationRequested)
                {
                    await teamsMeeting.CancellationTokenSource.CancelAsync();
                }
            }
            finally
            {
                teamsMeeting.CancellationTokenSource.Dispose();
                teamsMeeting.Task.Dispose();
            }
        }

        var cancellationTokenSource = new CancellationTokenSource();
        _teamsMeeting = (
            ManageTeamsMeetingWindowLifeAsync(automationElement, cancellationToken, cancellationTokenSource.Token),
            cancellationTokenSource
        );
    }

    private void HandleTeamsMeetingShareWindow(AutomationElement automationElement)
    {
        if (_meetingWindowShareActive)
        {
            return;
        }

        _meetingWindowShareActive = true;

        LogInfo("Teams screen share window opened");

        UpdateTeamsMainWindowPosition();

        var hasRequestControlButton = true; // FindTakeControlElement(automationElement) != null;
        PositionTeamsShareWindow(automationElement, hasRequestControlButton);

        Once(
            automationElement,
            WindowPattern.WindowClosedEvent,
            () =>
            {
                _meetingWindowShareActive = false;

                UpdateTeamsMainWindowPosition();
            }
        );

        LogInfo("Teams screen share window moved");

        // var hasRequestControlButtonCheckCount = 0;
        // while (!hasRequestControlButton && hasRequestControlButtonCheckCount++ < 5)
        // {
        //     await Task.Delay(250, cancellationToken);
        //     hasRequestControlButton = FindTakeControlElement(automationElement) != null;
        // }
        //
        // if (hasRequestControlButton)
        // {
        //     PositionTeamsShareWindow(automationElement, hasRequestControlButton);
        //     LogInfo("Teams screen share window moved again after seeing take control");
        // }
    }

    private void HandleTeamsThumbnail(AutomationElement automationElement, Rect size, CancellationToken cancellationToken)
    {
        LogInfo($"Teams thumbnail opened ({size.Width}x{size.Height})");

        var thumbnailHandle = new HWND(new IntPtr(automationElement.Current.NativeWindowHandle));
        _teamsThumbnailHandle = thumbnailHandle;

        _ = PInvoke.SetWindowPos(
            thumbnailHandle,

            // Keep the thumbnail top-most
            WindowPosInsertAfter.TopMost.Value,
            (int) Math.Round(ScreenWidth * TeamsThumbnailLeftRatio),
            (int) Math.Round(ScreenHeight * TeamsThumbnailTopRatio),
            (int) size.Width,
            (int) size.Height,
            default
        );

        Once(
            automationElement,
            WindowPattern.WindowClosedEvent,
            () =>
            {
                _ = Task.Run(
                    async () =>
                    {
                        LogInfo("Thumbnail closed");

                        await Task.Delay(500, cancellationToken);

                        // Still minimized or hidden: the meeting isn't back on screen
                        if (_meetingState == MeetingState.Thumbnail
                            && !(_teamsMeetingWindowHandle is { } meetingWindowHandle && !IsOnScreen(meetingWindowHandle)))
                        {
                            UpdateMeetingLayout(MeetingState.Window, cancellationToken);
                        }
                    },
                    cancellationToken
                );
            }
        );

        UpdateMeetingLayout(MeetingState.Thumbnail, cancellationToken);

        LogInfo("Teams thumbnail moved");
    }

    private void PositionTeamsShareWindow(AutomationElement automationElement, bool hasRequestControlButton)
    {
        var topPadding = TeamsShareWindowStatusBarPadding
            + (hasRequestControlButton ? TeamsShareWindowToolbarPadding : 0);

        RestoreWindow(
            automationElement,
            "Snapped top-right",
            x: GetPosX(false),
            y: TeamsShareWindowBottomPadding - topPadding,
            width: HalvedWindowWidth,
            height: HalvedWindowHeight(true) + WindowPadding + topPadding + TeamsShareWindowBottomPadding,
            WindowPosInsertAfter.None
        );
    }

    private void PutWindowInQuadrant(AutomationElement automationElement, bool left, bool top, WindowPosInsertAfter insertAfter)
    {
        CustomSnapWindow(
            automationElement,
            top,
            left,
            false,
            HalvedWindowHeight(top),
            insertAfter
        );
    }

    [Pure]
    private static int HalvedWindowHeight(bool top)
    {
        var ratio = top
            ? TopRatio
            : (1 - TopRatio);
        return (int) Math.Round(FreeScreenHeight * ratio) + WindowPadding;
    }

    [Pure]
    private static int GetPosY(bool top)
    {
        return top ? 0 : (int) Math.Round(TopRatio * FreeScreenHeight);
    }

    [Pure]
    private static int GetPosX(bool left)
    {
        return (left ? 0 : (ScreenWidth / 2)) - WindowPadding;
    }

    /// <summary>
    /// Full height, from about a quarter of the screen to near its right edge.
    /// </summary>
    private void PutApolloWindowOutsideMeetings(AutomationElement automationElement, WindowPosInsertAfter insertAfter)
    {
        var visibleLeft = (int) Math.Round(ScreenWidth * ApolloLeftRatio);
        var visibleRight = (int) Math.Round(ScreenWidth * ApolloRightRatio);

        RestoreWindow(
            automationElement,
            "Apollo outside meetings",
            x: visibleLeft - WindowPadding,
            y: 0,
            width: visibleRight - visibleLeft + (WindowPadding * 2),
            height: FullWindowHeight,
            insertAfter
        );
    }

    private void PutWindowInHorizontalHalf(AutomationElement automationElement, bool top, WindowPosInsertAfter insertAfter, bool loose = false)
    {
        CustomSnapWindow(
            automationElement,
            top,
            true,
            true,
            HalvedWindowHeight(top),
            insertAfter,
            loose: true
        );
    }

    private void PutWindowInVerticalHalf(AutomationElement automationElement, bool left, WindowPosInsertAfter insertAfter)
    {
        CustomSnapWindow(
            automationElement,
            true,
            left,
            false,
            FullWindowHeight,
            insertAfter
        );
    }

    // private void SnapWindow(AutomationElement automationElement, bool top, bool left, int width, int height)
    // {
    //     var rectangle = automationElement.Current.BoundingRectangle;
    //     if (IsAboutSize(automationElement, width, height))
    //     {
    //         LogInfo($"Skipping resize to {width}x{height} (currently {rectangle.Width}x{rectangle.Height}) of {automationElement.Current.Name}");
    //         return;
    //     }
    //
    //     MaximizeWindow(
    //         automationElement,
    //         GetPosX(left),
    //         GetPosY(top),
    //         width,
    //         height
    //     );
    // }

#pragma warning disable CA1822
    private void CustomSnapWindow(
#pragma warning restore CA1822
        AutomationElement automationElement,
        bool top,
        bool left,
        bool fullWidth,
        int height,
        WindowPosInsertAfter insertAfter,
        bool loose = false
    )
    {
        RestoreWindow(automationElement, top, left, fullWidth, height, insertAfter, loose: loose);
    }

    private struct WindowPosInsertAfter
    {
        public static readonly WindowPosInsertAfter Bottom = new(new HWND(1));
        public static readonly WindowPosInsertAfter NoTopMost = new(new HWND(-2));
        public static readonly WindowPosInsertAfter Top = new(new HWND(0));
        public static readonly WindowPosInsertAfter TopMost = new(new HWND(-1));
        public static readonly WindowPosInsertAfter None = new(default);

        public HWND Value { get; }

        public WindowPosInsertAfter(HWND insertAfterWindow)
        {
            Value = insertAfterWindow;
        }
    }

    private void RestoreWindow(AutomationElement automationElement, bool top, bool left, bool fullWidth, int height, WindowPosInsertAfter insertAfter, bool loose = false)
    {
        var width = fullWidth ? FullWindowWidth : HalvedWindowWidth;

        IReadOnlyCollection<string> positionNameValues =
        [
            top ? "top" : "bottom",
            .. fullWidth
                ? []
                : new[]
                {
                    left ? "left" : "right",
                },
        ];

        var positionNames = string.Join("-", positionNameValues);
        RestoreWindow(
            automationElement,
            $"snap {positionNames}",
            GetPosX(left),
            GetPosY(top),
            width,
            height,
            insertAfter,
            loose: loose
        );
    }

#pragma warning disable CA1822
    private void RestoreWindow(AutomationElement automationElement, string action, int x, int y, int width, int height,
        WindowPosInsertAfter insertAfter, bool loose = false)
#pragma warning restore CA1822
    {
        if (IsAboutSize(automationElement, width, height, loose: loose)
            && IsAboutPosition(automationElement, x, y, loose: loose))
        {
            // var currentRectangle = automationElement.Current.BoundingRectangle;
            // LogInfo(
            //     $"Skipping resize to {width}x{height} and position to {x} {y} "
            //     + $"(currently {currentRectangle.Width}x{currentRectangle.Height} at {currentRectangle.X},{currentRectangle.Y}) of {name}"
            // );
            return;
        }

        lock (_lock)
        {
            try
            {
                var name = automationElement.Current.Name;
                var window = automationElement.Current;
                _movingWindow = window;

                LogInfo(
                    $"Start {action} {window.Name} ({window.FrameworkId}, {window.ControlType.ProgrammaticName}, {window.ItemType}, {window.ClassName})"
                );

                var nativeWindowHandle = window.NativeWindowHandle;
                var windowHandle = new HWND(new IntPtr(nativeWindowHandle));

                // var setForegroundResult = PInvoke.SetForegroundWindow(windowHandle);
                //
                // if (!setForegroundResult)
                // {
                //     LogError(new InvalidOperationException($"Error putting window {name} in foreground"));
                // }

                var placementResult = PInvoke.SetWindowPlacement(
                    windowHandle,
                    new WINDOWPLACEMENT
                    {
                        showCmd = SHOW_WINDOW_CMD.SW_RESTORE,
                        rcNormalPosition = new RECT(x, y, x + width, y + height),
                        ptMinPosition = new Point(x, y),
                        ptMaxPosition = new Point(x, y),
                        length = (uint) Marshal.SizeOf<WINDOWPLACEMENT>(),
                    }
                );

                if (!placementResult)
                {
                    LogError(new InvalidOperationException($"Error code restoring window {name}"));
                }

                var posResult = PInvoke.SetWindowPos(
                    windowHandle,
                    WindowPosInsertAfter.Top.Value,
                    x,
                    y,
                    width,
                    height,
                    SET_WINDOW_POS_FLAGS.SWP_NOZORDER
                );

                if (!posResult)
                {
                    LogError(new InvalidOperationException($"Error code {posResult} positioning window {name}"));
                }
            }
            finally
            {
                _movingWindow = null;
            }
        }

        LogInfo($"Finished {action} {automationElement.Current.Name}");
    }

    private static void MinimizeWindow(AutomationElement automationElement)
    {
        var windowHandle = new HWND(new IntPtr(automationElement.Current.NativeWindowHandle));
        var placementResult = PInvoke.SetWindowPlacement(
            windowHandle,
            new WINDOWPLACEMENT
            {
                showCmd = SHOW_WINDOW_CMD.SW_MINIMIZE,
                length = (uint) Marshal.SizeOf<WINDOWPLACEMENT>(),
            }
        );

        if (!placementResult)
        {
            throw new InvalidOperationException("Error code restoring window");
        }
    }

    // private static void MaximizeWindow(AutomationElement automationElement, int? x = null, int? y = null, int width = FullWindowWidth, int height = MaxWindowHeight)
    // {
    //     var windowHandle = new HWND(new IntPtr(automationElement.Current.NativeWindowHandle));
    //     
    //     if (x is null || y is null)
    //     {
    //         var placement = new WINDOWPLACEMENT();
    //         if (!PInvoke.GetWindowPlacement(windowHandle, ref placement))
    //         {
    //             throw new InvalidOperationException("Error GetWindowPlacement");
    //         }
    //         
    //         var maxPos = placement.ptMaxPosition;
    //         x ??= maxPos.X;
    //         y ??= maxPos.Y;
    //     }
    //     
    //     var windowLongExStyle = PInvoke.GetWindowLong(windowHandle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
    //     if ((windowLongExStyle & 0x00000080L) != 0)
    //     {
    //         throw new InvalidOperationException($"Invalid window long ex style {windowLongExStyle}");
    //     }
    //     
    //     var l = PInvoke.GetWindowLong(windowHandle, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
    //     if (0 == PInvoke.SetWindowLong(windowHandle, WINDOW_LONG_PTR_INDEX.GWL_STYLE, (int) ((l | 0x01000000L) & (~0x20000000L))))
    //     {
    //         throw new InvalidOperationException("Error SetWindowLong");
    //     }
    //     
    //     var posResult = PInvoke.SetWindowPos(
    //         windowHandle,
    //         default,
    //         x.Value,
    //         y.Value,
    //         width,
    //         height,
    //         SET_WINDOW_POS_FLAGS.SWP_ASYNCWINDOWPOS
    //         | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE
    //         | SET_WINDOW_POS_FLAGS.SWP_DRAWFRAME
    //         | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED
    //         | SET_WINDOW_POS_FLAGS.SWP_NOZORDER
    //     );
    //     
    //     if (!posResult)
    //     {
    //         throw new InvalidOperationException("Error SetWindowPos");
    //     }
    // }

    private static void MaximizeWindow(AutomationElement automationElement)
    {
        var windowHandle = new HWND(new IntPtr(automationElement.Current.NativeWindowHandle));
        var placementResult = PInvoke.SetWindowPlacement(
            windowHandle,
            new WINDOWPLACEMENT
            {
                showCmd = SHOW_WINDOW_CMD.SW_MAXIMIZE,
                length = (uint) Marshal.SizeOf<WINDOWPLACEMENT>(),
            }
        );

        if (!placementResult)
        {
            throw new InvalidOperationException("Error code restoring window");
        }
    }

    private async Task ManageTeamsMeetingWindowLifeAsync(AutomationElement automationElement, CancellationToken serviceCancellationToken,
        CancellationToken cancellationToken)
    {
        using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var meetingCancellationToken = cancellationTokenSource.Token;

        try
        {
            Once(
                automationElement,
                WindowPattern.WindowClosedEvent,
                () =>
                {
                    LogInfo("Handling meeting close event");
                    // ReSharper disable once AccessToDisposedClosure
                    cancellationTokenSource.Cancel();
                }
            );

            var meetingWindowHandle = new HWND(new IntPtr(automationElement.Current.NativeWindowHandle));
            _teamsMeetingWindowHandle = meetingWindowHandle;

            // Minimized (or hidden) when the service starts while the meeting is in compact view: restoring it would leave compact view
            var wasMinimized = !IsOnScreen(meetingWindowHandle);
            if (!wasMinimized)
            {
                PutWindowInQuadrant(automationElement, true, true, WindowPosInsertAfter.None);
            }

            UpdateMeetingLayout(wasMinimized ? MeetingState.Thumbnail : MeetingState.Window, serviceCancellationToken);

            LogInfo("Teams meeting started");

            var wasThumbnailOnScreen = false;

            while (!meetingCancellationToken.IsCancellationRequested)
            {
                if (!IsAlive(automationElement))
                {
                    return;
                }

                // Minimizing the meeting window doesn't always open the compact view, so the window state drives the layout too.
                // During a screen share Teams hides the meeting window instead of minimizing it, and shows it again once the share stops
                var isMinimized = !IsOnScreen(meetingWindowHandle);
                if (isMinimized != wasMinimized)
                {
                    wasMinimized = isMinimized;
                    LogInfo($"Teams meeting window {(isMinimized ? "minimized or hidden" : "restored")}");

                    if (isMinimized && _meetingState == MeetingState.Window)
                    {
                        UpdateMeetingLayout(MeetingState.Thumbnail, serviceCancellationToken);
                    }
                    else if (!isMinimized && _meetingState == MeetingState.Thumbnail)
                    {
                        UpdateMeetingLayout(MeetingState.Window, serviceCancellationToken);
                    }
                }

                // The compact view can also be hidden instead of closed (e.g. when a screen share stops)
                var isThumbnailOnScreen = _teamsThumbnailHandle is { } thumbnailHandle && IsOnScreen(thumbnailHandle);
                if (wasThumbnailOnScreen && !isThumbnailOnScreen && !isMinimized && _meetingState == MeetingState.Thumbnail)
                {
                    LogInfo("Teams thumbnail gone while the meeting window is on screen");
                    UpdateMeetingLayout(MeetingState.Window, serviceCancellationToken);
                }

                wasThumbnailOnScreen = isThumbnailOnScreen;

                await Task.Delay(250, meetingCancellationToken);
            }
        }
        catch (OperationCanceledException oce)
        {
            LogInfo($"Meeting task got {oce.GetType().Name}");
        }
        catch (Exception e)
        {
            LogError(e);
        }
        finally
        {
            LogInfo("Meeting task finishing");
            _meetingWindowShareActive = false;
            _teamsMeetingWindowHandle = null;
            _teamsThumbnailHandle = null;
            UpdateMeetingLayout(MeetingState.None, serviceCancellationToken);
            LogInfo("Meeting task finished");
        }
    }

    private void UpdateTeamsMainWindowPosition()
    {
        if (_teamsMainWindow == null)
            return;

        if (_meetingState == MeetingState.None)
        {
            PutWindowInVerticalHalf(_teamsMainWindow, false, WindowPosInsertAfter.None);
        }
        else
        {
            if (_meetingWindowShareActive)
                PutWindowInQuadrant(_teamsMainWindow, false, false, WindowPosInsertAfter.None);
            else if (_meetingState == MeetingState.Window)
                PutWindowInQuadrant(_teamsMainWindow, false, true, WindowPosInsertAfter.None);
        }
    }

#pragma warning disable IDE0051
    private AutomationElement? FindControlElementWithLogging(AutomationElement parentAutomationElement, string nameMatch)
#pragma warning restore IDE0051
    {
        if (!_elementFindingCache.TryGetValue(nameMatch, out var cache))
        {
            cache = [];
            _elementFindingCache[nameMatch] = cache;
        }

        var openContentElements = parentAutomationElement
            .FindAll(
                TreeScope.Descendants,
                new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.NameProperty, nameMatch),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem)
                )
            )
            .OfType<AutomationElement>()
            .ToArray();

        foreach (var contentElement in openContentElements)
        {
            try
            {
                var currentName = contentElement.Current.Name;

                if (!cache.Add(currentName))
                {
                    continue;
                }

                LogInfo($"[finding control] {contentElement.Current.ControlType.ProgrammaticName}: {currentName}");
            }
            catch (ElementNotAvailableException)
            {
            }
        }

        return openContentElements.SingleOrDefault(x => x.Current.Name.Contains(nameMatch));
    }

    private void UpdateMeetingLayout(MeetingState state, CancellationToken serviceCancellationToken)
    {
        _meetingState = state;
        _layoutDuringMeetingTask = DoWork();
        LogInfo($"--- Queued meeting layout to {state} ---");
        return;

        async Task DoWork()
        {
            using var newCts = CancellationTokenSource.CreateLinkedTokenSource(serviceCancellationToken);
            var oldCts = Interlocked.CompareExchange(ref _layoutDuringMeetingCts, newCts, null);

            if (oldCts is not null && !oldCts.IsCancellationRequested)
            {
                LogInfo("Cancelling old layout");
                try
                {
                    await oldCts.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            var cancellationToken = newCts.Token;

            try
            {
                var windowPrevs = new Dictionary<int, HWND?>();
                HWND? prev = null;
                _ = PInvoke.EnumWindows(
                    (hwnd, _) =>
                    {
                        if (!hwnd.IsNull)
                        {
                            windowPrevs[((IntPtr) hwnd).ToInt32()] = prev;
                            prev = hwnd;
                        }

                        return true;
                    },
                    IntPtr.Zero
                );

                var tasks = AutomationElement
                    .RootElement
                    .FindAll(
                        TreeScope.Children,
                        new OrCondition(
                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane)
                        )
                    )
                    .OfType<AutomationElement>()
                    .Select(x => new
                        {
                            previousWindow = windowPrevs[x.Current.NativeWindowHandle],
                            automationElement = x,
                        }
                    )
                    .Select(x => Task.Run(
                            async () =>
                            {
                                var windowPosInsertAfter = x.previousWindow is not null
                                    ? new WindowPosInsertAfter(x.previousWindow.Value)
                                    : WindowPosInsertAfter.Top;

                                await HandleWindowAsync(x.automationElement, false, windowPosInsertAfter, cancellationToken);
                            },
                            cancellationToken
                        )
                    )
                    .Concat([Task.Run(UpdateTeamsMainWindowPosition, cancellationToken)])
                    .ToArray();
                await Task.WhenAll(tasks);
                LogInfo($"--- Finished meeting layout to {state} ---");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                LogError(e);
            }
        }
    }

    private static string? TryGetName(AutomationElement automationElement)
    {
        try
        {
            return automationElement.Current.Name;
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
    }

    /// <summary>
    /// Exists, shown and not minimized.
    /// </summary>
    private static bool IsOnScreen(HWND windowHandle)
    {
        return PInvoke.IsWindow(windowHandle)
            && PInvoke.IsWindowVisible(windowHandle)
            && !PInvoke.IsIconic(windowHandle);
    }

    private static bool IsAlive(AutomationElement automationElement)
    {
        try
        {
            _ = automationElement.Current.Name;
            return true;
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
    }

    private static async Task<(string Name, string Process)?> WaitForNameAsync(
        AutomationElement automationElement,
        CancellationToken cancellationToken
    )
    {
        var processTask = Task.Run(
            () =>
            {
                using var process = Process.GetProcessById(automationElement.Current.ProcessId);
                return process.ProcessName;
            },
            cancellationToken
        );
        var name = TryGetName(automationElement);
        var start = DateTime.Now;

        while (string.IsNullOrEmpty(name))
        {
            if ((DateTime.Now - start) > MaxWaitForName)
            {
                return null;
            }

            await Task.Delay(100, cancellationToken);
            name = TryGetName(automationElement);
        }

        return (name, await processTask);
    }

    private static async Task<string?> WaitForDifferentNameAsync(
        string currentName,
        AutomationElement automationElement,
        CancellationToken cancellationToken
    )
    {
        var name = TryGetName(automationElement);
        var start = DateTime.Now;

        while (currentName == name)
        {
            if ((DateTime.Now - start) > MaxWaitForName)
            {
                return null;
            }

            await Task.Delay(100, cancellationToken);
            name = TryGetName(automationElement);
        }

        return name;
    }

    private static bool IsAbout(double value, double reference, bool loose = false)
    {
        var absoluteDifference = Math.Abs(value - reference);

        if (Math.Abs(reference) < double.Epsilon)
        {
            return absoluteDifference < double.Epsilon;
        }

        var threshold = loose ? IsAboutThresholdRatioLoose : IsAboutThresholdRatioPrecise;
        return (absoluteDifference / Math.Abs(reference)) < threshold;
    }

    private static bool IsAboutSize(AutomationElement element, double referenceWidth, double referenceHeight, bool loose = false)
    {
        try
        {
            return IsAbout(element.Current.BoundingRectangle.Height, referenceHeight, loose: loose)
                && IsAbout(element.Current.BoundingRectangle.Width, referenceWidth, loose: loose);
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
    }

    private static bool IsAboutPosition(AutomationElement element, bool top, bool left, bool loose = false)
    {
        return IsAboutPosition(element, GetPosX(left), GetPosY(top), loose: loose);
    }

    private static bool IsAboutPosition(AutomationElement element, int x, int y, bool loose = false)
    {
        try
        {
            return IsAbout(element.Current.BoundingRectangle.Left, x, loose: loose)
                && IsAbout(element.Current.BoundingRectangle.Top, y, loose: loose);
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
    }

    private void Once(AutomationElement automationElement, AutomationEvent automationEvent, Action onClose)
    {
        AutomationEventHandler automationEventHandler = default!;
        automationEventHandler = (_, _) =>
        {
            try
            {
                // ReSharper disable once AccessToModifiedClosure
                Automation.RemoveAutomationEventHandler(automationEvent, automationElement, automationEventHandler);
            }
            catch (Exception e)
            {
                LogError(e);
            }

            onClose();
        };

        Automation.AddAutomationEventHandler(
            automationEvent,
            automationElement,
            TreeScope.Element,
            automationEventHandler
        );
    }
}