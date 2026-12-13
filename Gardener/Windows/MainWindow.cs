using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Gardener.Helpers;
using Gardener.Localization;
using XivHubPluginKit.UI;

namespace Gardener.Windows
{
    /// <summary>
    /// Gardener's one window: a <see cref="Hub.Shell"/> with the Garden, Goal, Reminders, Log and Settings
    /// pages. Each page lives in its own <c>MainWindow.*.cs</c> file.
    /// </summary>
    public partial class MainWindow : Window, IDisposable
    {
        private const int GardenPage = 0, GoalPage = 1, RemindersPage = 2, LogPage = 3, SettingsPage = 4;

        private static int page;

        // Cross-page navigation from a Reminders line to the Garden page's matching patch fold. Consumed
        // for exactly one Draw() frame and cleared there: RequestGardenTab selects the Garden page and
        // RequestedPatchKey forces that patch's fold open, so a stale request can never pin either.
        public static string? RequestedPatchKey;
        public static bool RequestGardenTab;

        private readonly Configuration cfg;

        public MainWindow(Configuration configuration) : base("Gardener###GardenerMain")
        {
            cfg = configuration;
            SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(440, 380),
                MaximumSize = new Vector2(4000, 4000),
            };
            Size = new Vector2(860, 620);
            SizeCondition = ImGuiCond.FirstUseEver;
        }

        public void Dispose() { }

        /// <summary>Opens the window on its Settings page, for the plugin installer's settings button.</summary>
        public void OpenSettings()
        {
            IsOpen = true;
            page = SettingsPage;
            BringToFront();
        }

        public override void Draw()
        {
            Hub.Theme.FocusGlow();
            if (RequestGardenTab)
                page = GardenPage;

            Hub.NavItem[] pages =
            [
                new(FontAwesomeIcon.Seedling, Strings.Garden_TabLabel),
                new(FontAwesomeIcon.FlagCheckered, Strings.Goal_TabLabel),
                new(FontAwesomeIcon.Bell, Strings.Reminders_TabLabel, Reminders.DueToTend.Count + Reminders.AboutToWither.Count),
                new(FontAwesomeIcon.List, Strings.Log_TabLabel),
                new(FontAwesomeIcon.Cog, Strings.Settings_NavLabel),
            ];
            var brand = new Hub.Brand(Plugin.Name, Plugin.PluginInterface.Manifest.AssemblyVersion.ToString(3));
            using (Hub.Shell("gardener", brand, pages, ref page))
            {
                switch (page)
                {
                    case GardenPage: DrawGardenPage(); break;
                    case GoalPage: DrawGoalPage(); break;
                    case RemindersPage: DrawRemindersPage(); break;
                    case LogPage: DrawLogPage(); break;
                    default: DrawSettingsPage(); break;
                }
            }
        }

        private static void DrawLogPage()
        {
            Hub.PageHeader(Strings.Log_TabLabel, Strings.Log_PageIntro);
            var entries = ActivityLog.Entries;
            if (entries.Count == 0)
            {
                Hub.Empty(FontAwesomeIcon.List, Strings.Log_EmptyTitle, Strings.Log_EmptyText);
                return;
            }
            using (Hub.Scroll("log"))
                foreach (var entry in entries)
                    Hub.Text(Loc.Format(Strings.Log_EntryLine, entry.Time, entry.Message), entry.Tone);
        }

        /// <summary>A popup's confirm and cancel buttons, right-aligned. True when the action is confirmed; the popup closes either way.</summary>
        private static bool ConfirmButtons(string id, bool destructive = false)
        {
            var confirmed = false;
            using (var row = Hub.Row(id, Hub.Justify.End))
            {
                using (row.Item())
                    if (Hub.Quiet(Strings.Common_Cancel))
                        ImGui.CloseCurrentPopup();
                using (row.Item())
                    if (destructive ? Hub.Danger(Strings.Common_Confirm) : Hub.Secondary(Strings.Common_Confirm))
                    {
                        confirmed = true;
                        ImGui.CloseCurrentPopup();
                    }
            }
            return confirmed;
        }
    }
}
