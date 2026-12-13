using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Gardener.Game;
using Gardener.Helpers;
using Gardener.Localization;
using XivHubPluginKit.Inventory;
using XivHubPluginKit.UI;

namespace Gardener.Windows
{
    /// <summary>The Settings page: the UI language, then how runs behave, what gets planted and fertilized,
    /// reminders, data health and developer tools, and the shared appearance settings last.</summary>
    public partial class MainWindow
    {
        // Labels indexed by SoilPreference's declaration order; a mismatch would silently pick the wrong family
        // or the wrong pinned-soil mode. A property, not a cached array: Strings.* resolves through the current
        // Loc.Culture on every access, so caching would freeze the labels at the language active on first draw.
        private static string[] SoilPreferenceLabels =>
        [
            Strings.Config_SoilPreference_HighestThanalan,
            Strings.Config_SoilPreference_HighestShroud,
            Strings.Config_SoilPreference_HighestLaNoscean,
            Strings.Config_SoilPreference_Fixed,
        ];

        // "" / "en" / "es" written to Configuration.UiLanguageOverride, indexed like DrawLanguageChoice's labels.
        private static readonly string[] LanguageCodes = { "", "en", "es" };

        /// <summary>Soil and fertilizer names are long; their choices get a wider control column.</summary>
        private const float ItemControlWidth = 300f;

        // The dev log URL while it is typed, so a half-typed URL is never used.
        private string? devLogUrlDraft;

        private void DrawSettingsPage()
        {
            Hub.PageHeader(Strings.Settings_NavLabel, Strings.Settings_PageIntro);
            DrawLanguageChoice();

            using (var cols = Hub.Columns("settings", Hub.Track.Settings(), Hub.Track.Settings(ItemControlWidth)))
            {
                cols.Next();
                DrawAutomationSettings();
                DrawReminderSettings();
                DrawDeveloperSettings();
                cols.Next();
                DrawPlantingSettings();
                DrawFertilizerSettings();
                DrawDataSettings();
            }
            DrawDataGaps();

            using (var fold = Hub.Collapsible("appearance", Strings.Config_Theme_Header, Strings.Config_Theme_SharedNote))
                if (fold.Open)
                    Hub.ThemeEditor();
        }

        /// <summary>Writes <see cref="Configuration.UiLanguageOverride"/> and applies it through
        /// <see cref="Loc.SetLanguage"/>, so the switch shows on the next frame without a reload.</summary>
        private void DrawLanguageChoice()
        {
            string[] labels = [Strings.Config_Language_Automatic, Strings.Config_Language_English, Strings.Config_Language_Spanish];
            var current = Math.Max(0, Array.IndexOf(LanguageCodes, cfg.UiLanguageOverride));
            Hub.Field(Strings.Config_Language_Label);
            if (!Hub.Select("##language", labels, ref current))
                return;
            cfg.UiLanguageOverride = LanguageCodes[current];
            cfg.Save();
            Loc.SetLanguage(string.IsNullOrEmpty(cfg.UiLanguageOverride) ? Plugin.PluginInterface.UiLanguage : cfg.UiLanguageOverride);
        }

        private void DrawAutomationSettings()
        {
            using var s = Hub.SettingsGroup("automation", Strings.Config_Automation_Header);
            if (s.Slider(Strings.Config_Automation_StepDelayMs, Strings.Config_Automation_SlowerReliable, ref cfg.StepDelayMs, 100, 4000))
                cfg.Save();
            if (s.Slider(Strings.Config_Automation_BedDelayMs, Strings.Config_Automation_SlowerReliable, ref cfg.BedDelayMs, 200, 6000))
                cfg.Save();
            if (s.Slider(Strings.Config_Automation_MenuTimeoutMs, null, ref cfg.MenuTimeoutMs, 1000, 15000))
                cfg.Save();
            if (s.Switch(Strings.Config_Automation_StopIfPlayerMoves, null, ref cfg.StopIfPlayerMoves))
                cfg.Save();
            if (cfg.StopIfPlayerMoves && s.Slider(Strings.Config_Automation_MoveAbortDistance, null, ref cfg.MoveAbortDistance, 1f, 10f, "0.0"))
                cfg.Save();
            if (s.Slider(Strings.Config_Automation_BedReachDistance, null, ref cfg.BedReachDistance, 1f, 15f, "0.0"))
                cfg.Save();
            if (s.Switch(Strings.Config_Automation_ConfirmBeforeRun, null, ref cfg.ConfirmBeforeRun))
                cfg.Save();
        }

        private void DrawPlantingSettings()
        {
            using var s = Hub.SettingsGroup("planting", Strings.Config_Planting_Header, ItemControlWidth);
            SoilChoice(s, Strings.Config_Planting_SoilForCross, ref cfg.SoilForCross);
            SoilChoice(s, Strings.Config_Planting_SoilForYield, ref cfg.SoilForYield);
            if (cfg.SoilForCross != SoilPreference.Fixed && cfg.SoilForYield != SoilPreference.Fixed)
                return;

            // Every recognised topsoil, marked when not held. Still pickable: pinning a soil the player plans
            // to buy is a normal setup step, not a mistake to block.
            var held = Bags.Scan().Select(slot => slot.ItemId).ToHashSet();
            var soils = GardeningItems.Soils.Select(soil => soil.ItemId).ToList();
            var pick = soils.IndexOf(cfg.FixedSoilItemId);
            if (s.Row(Strings.Config_Planting_PinnedSoilHeader)
                && Hub.Select("##fixedsoil", soils.Select(id => HeldLabel(id, held)).ToList(), ref pick, s.ControlWidth))
            {
                cfg.FixedSoilItemId = soils[pick];
                cfg.Save();
            }
        }

        private void SoilChoice(Hub.SettingsScope s, string label, ref SoilPreference preference)
        {
            var v = (int)preference;
            if (!s.Choice(label, null, SoilPreferenceLabels, ref v, Strings.Config_Planting_Intro))
                return;
            preference = (SoilPreference)v;
            cfg.Save();
        }

        private void DrawFertilizerSettings()
        {
            using var s = Hub.SettingsGroup("fertilizer", Strings.Config_Fertilizer_Header, ItemControlWidth);
            if (s.Switch(Strings.Config_Fertilizer_OnlyGrowing, null, ref cfg.FertilizeOnlyGrowing))
                cfg.Save();
            if (s.Slider(Strings.Config_Fertilizer_CooldownMinutes, null, ref cfg.FertilizeCooldownMin, 30, 180, help: Strings.Config_Fertilizer_CooldownNote))
                cfg.Save();

            // 0 is "Automatic", the same first-held default GardeningItems.BestFertilizer falls back to.
            var held = Bags.Scan().Select(slot => slot.ItemId).ToHashSet();
            var ids = new List<uint> { 0 };
            ids.AddRange(GardeningItems.Fertilizers);
            var labels = ids.Select(id => id == 0 ? Strings.Config_Fertilizer_AutomaticFirstHeld : HeldLabel(id, held)).ToList();
            var pick = Math.Max(0, ids.IndexOf(cfg.FixedFertilizerItemId));
            if (s.Row(Strings.Config_Fertilizer_WhichHeader) && Hub.Select("##fixedfertilizer", labels, ref pick, s.ControlWidth))
            {
                cfg.FixedFertilizerItemId = ids[pick];
                cfg.Save();
            }
        }

        /// <summary>An item's name, followed by "(not held)" when the bags do not hold it.</summary>
        private static string HeldLabel(uint itemId, HashSet<uint> held) =>
            held.Contains(itemId) ? ItemSheet.Name(itemId) : string.Concat(ItemSheet.Name(itemId), " ", Strings.Config_NotHeld);

        private void DrawReminderSettings()
        {
            using var s = Hub.SettingsGroup("reminders", Strings.Config_Reminders_Header);
            if (s.Switch(Strings.Config_Reminders_ShowDtr, null, ref cfg.DtrEnabled))
                cfg.Save();
            if (s.Slider(Strings.Config_Reminders_WiltWarningHours, null, ref cfg.WiltWarningHours, 1, 24))
                cfg.Save();
            if (s.Switch(Strings.Config_Reminders_ChatEcho, null, ref cfg.ChatReminders))
                cfg.Save();
            if (cfg.ChatReminders && s.Slider(Strings.Config_Reminders_ChatIntervalMinutes, null, ref cfg.ReminderIntervalMin, 5, 120))
                cfg.Save();
            if (s.Switch(Strings.Config_Reminders_NarrateSweeps, null, ref cfg.NarrateSweepActions, Strings.Config_Reminders_NarrateSweepsNote))
                cfg.Save();
        }

        /// <summary>The setting that feeds the harvest-window calibration in <see cref="Gardener.Journal.Calibration"/>,
        /// and whether the bundled data's provenance and gaps show below.</summary>
        private void DrawDataSettings()
        {
            using var s = Hub.SettingsGroup("data", Strings.Config_Data_Header, ItemControlWidth);
            if (s.Switch(Strings.Config_Data_CollectGrowSamples, null, ref cfg.CollectGrowSamples, Strings.Config_Data_CollectGrowSamplesNote))
                cfg.Save();
            if (s.Switch(Strings.Config_Data_ShowGapWarnings, null, ref cfg.ShowDataGapWarnings))
                cfg.Save();
        }

        /// <summary>
        /// The bundled table's provenance and the gaps <see cref="SeedTable.Validate"/> found against the live
        /// sheet, so a stale bundle shows in settings instead of silently planting the wrong seed or dropping
        /// one from the planner.
        /// </summary>
        private void DrawDataGaps()
        {
            if (!cfg.ShowDataGapWarnings)
                return;

            var provenance = SeedTable.Provenance;
            Hub.Hint(Loc.Format(Strings.Config_Data_Generated, provenance.Generated));
            Hub.Hint(Loc.Format(Strings.Config_Data_LotlabCommit, provenance.LotlabCommit));
            Hub.Hint(Loc.Format(Strings.Config_Data_Nick75gCommit, provenance.Nick75gCommit));
            Hub.Hint(Loc.Format(Strings.Config_Data_XivapiSchema, provenance.XivapiSchema));
            Hub.Hint(Loc.Format(Strings.Config_Data_XivapiVersion, provenance.XivapiVersion));

            var gaps = SeedTable.DataGaps;
            DrawGapList("bundled-missing-sheet", Strings.Config_Data_GapBundledMissing, gaps.BundledRowsMissingFromSheet.Select(g => (g.Row, g.Name)).ToList());
            DrawGapList("live-missing-bundle", Strings.Config_Data_GapLiveMissing, gaps.LiveRowsMissingFromBundle.Select(g => (g.Row, g.Name)).ToList());
            DrawGapList("no-grow-time", Strings.Config_Data_GapNoGrowTime, gaps.RowsWithNoGrowTime.Select(g => (g.Row, g.Name)).ToList());
            DrawGapList("no-cross-data", Strings.Config_Data_GapNoCrossData, gaps.RowsAbsentFromCrossData.Select(g => (g.Row, g.Name)).ToList());
            DrawGapList("soil-missing-table", Strings.Config_Data_GapSoilMissing, GardeningItems.LiveSoilsMissingFromTable.Select(g => (g.ItemId, g.Name)).ToList());
        }

        /// <summary>One gap list as a fold whose meta is its count, amber while it has entries.</summary>
        private static void DrawGapList(string id, string label, IReadOnlyList<(uint Id, string Name)> gaps)
        {
            using var fold = Hub.Collapsible("gap-" + id, label, Formats.Number(gaps.Count), metaTone: gaps.Count > 0 ? Hub.Tone.Warn : Hub.Tone.Muted);
            if (!fold.Open)
                return;
            foreach (var gap in gaps)
                Hub.Text($"{gap.Id}: {gap.Name}");
        }

        private void DrawDeveloperSettings()
        {
            using (var s = Hub.SettingsGroup("developer", Strings.Config_Developer_Header))
            {
                if (s.Switch(Strings.Config_Developer_EnableTelemetry, Strings.Config_Developer_TelemetryDesc, ref cfg.DevLog))
                    cfg.Save();
                devLogUrlDraft ??= cfg.DevLogUrl;
                if (s.Input(Strings.Config_Developer_LogUrl, null, ref devLogUrlDraft, 256, "e.g. http://127.0.0.1:9999/log"))
                {
                    cfg.DevLogUrl = devLogUrlDraft.Trim();
                    cfg.Save();
                    devLogUrlDraft = null;
                }
                else if (!ImGui.IsItemActive())
                    devLogUrlDraft = null;

                if (s.Row(Strings.Garden_DebugDumpHeader))
                {
                    if (Hub.Secondary(Strings.Garden_DumpButton))
                        DebugDump.Run(menu: false);
                    Hub.Next();
                    if (Hub.Secondary(Strings.Garden_DumpMenuButton))
                        DebugDump.Run(menu: true);
                }
            }

            if (DebugDump.LastDumpPath is not { } path)
                return;
            Hub.Hint(path);
            if (Hub.SmallButton(Strings.Garden_CopyButton + "##copyLastDump"))
                DebugDump.QueueClipboardCopy();
        }
    }
}
