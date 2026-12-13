using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Interface.Utility.Raii;
using Gardener.Game;
using Gardener.Helpers;
using Gardener.Journal;
using Gardener.Localization;
using XivHubPluginKit.UI;

namespace Gardener.Windows
{
    /// <summary>
    /// The Reminders page: the four journal-only due lists from <see cref="Reminders"/>, grouped by house
    /// then patch. Wilt and wither times are stated as exact local times, never hedged; a harvest reminder
    /// built only from <c>LastSeenStage == 4</c> says "mature", never "ready", until a passed harvest window
    /// backs that claim up.
    /// </summary>
    public partial class MainWindow
    {
        private static void DrawRemindersPage()
        {
            Hub.PageHeader(Strings.Reminders_TabLabel, Strings.Reminders_PageIntro);

            // Tending and wither risk need no house permission: any character can water any outdoor
            // garden, so unlike harvesting these two never carry a reach note.
            ReminderSection("tend", Reminders.DueToTend.Count, Hub.Tone.Warn, Strings.Reminders_DueToTendHeader, Strings.Reminders_AllTended,
                () => DrawReminderGroup(Reminders.DueToTend, Hub.Tone.Warn,
                    e => Loc.Format(Strings.Reminders_TendLine, e.SeedName, Formats.Number(e.BedNumber), Formats.LocalDateTime(e.At.ToLocalTime()))));

            ReminderSection("wither", Reminders.AboutToWither.Count, Hub.Tone.Bad, Strings.Reminders_AboutToWitherHeader, Strings.Reminders_NothingWithering,
                () => DrawReminderGroup(Reminders.AboutToWither, Hub.Tone.Bad,
                    e => Loc.Format(Strings.Reminders_WitherLine, e.SeedName, Formats.Number(e.BedNumber), Formats.LocalDateTime(e.At.ToLocalTime()))));

            ReminderSection("harvest", Reminders.ReadyToHarvest.Count, Hub.Tone.Good, Strings.Reminders_ReadyHeader, Strings.Reminders_NothingReady,
                DrawHarvestGroup);
            // Outside the section on purpose: the note explains why a bed that has matured may not be listed,
            // so an empty list is exactly when the player needs to read it.
            Hub.Hint(Strings.Garden_HarvestLagNote);

            ReminderSection("timing", Reminders.TimingUnknown.Count, Hub.Tone.Muted, Strings.Reminders_TimingUnknownHeader, Strings.Reminders_AllTimingKnown,
                DrawTimingUnknownGroup);
        }

        /// <summary>One of the four sections: a card with its counted heading when <paramref name="count"/> is
        /// above zero, otherwise the empty-state line alone; a section with nothing due does not also print a
        /// heading saying so.</summary>
        private static void ReminderSection(string id, int count, Hub.Tone tone, string headerTemplate, string emptyText, Action drawBody)
        {
            if (count == 0)
            {
                Hub.Text(emptyText, Hub.Tone.Muted);
                return;
            }

            using var card = Hub.Card("reminders-" + id);
            Hub.Text(Loc.Format(headerTemplate, Formats.Number(count)), tone);
            drawBody();
        }

        /// <summary>Entries by house, then by patch when the house has more than one, each patch's lines indented under it.</summary>
        private static void ForEachPatch<T>(IEnumerable<T> entries, Func<T, ReminderEntry> entryOf, Action<IGrouping<string, T>> drawPatch)
        {
            foreach (var houseGroup in entries.GroupBy(e => entryOf(e).HouseKey))
            {
                Hub.Text(PatchLabel.HouseHeader(houseGroup.Key));
                var showPatchLine = GardenJournal.PatchCountForHouse(houseGroup.Key) > 1;
                foreach (var patchGroup in houseGroup.GroupBy(e => entryOf(e).PatchKey))
                {
                    using var id = ImRaii.PushId(patchGroup.Key);
                    Indented(() =>
                    {
                        if (showPatchLine)
                            Hub.Caption(PatchLabel.FromKey(patchGroup.Key));
                        drawPatch(patchGroup);
                    });
                }
            }
        }

        private static void DrawReminderGroup(IReadOnlyList<ReminderEntry> entries, Hub.Tone tone, Func<ReminderEntry, string> lineText) =>
            ForEachPatch(entries, e => e, patch =>
            {
                foreach (var entry in patch.OrderBy(e => e.BedNumber))
                    Hub.Text(lineText(entry), tone);
            });

        private static void DrawHarvestGroup() =>
            ForEachPatch(Reminders.ReadyToHarvest, h => h.Entry, patch =>
            {
                foreach (var harvest in patch.OrderBy(h => h.Entry.BedNumber))
                {
                    var text = harvest.FromWindow
                        ? Loc.Format(Strings.Reminders_HarvestWindowLine, harvest.Entry.SeedName,
                            Formats.Number(harvest.Entry.BedNumber),
                            Formats.LocalDateTime(harvest.Window.Earliest!.Value.ToLocalTime()),
                            Formats.LocalTime(harvest.Window.Latest!.Value.ToLocalTime()),
                            HarvestConfidenceText(harvest.Window))
                        : Loc.Format(Strings.Reminders_HarvestMatureLine, harvest.Entry.SeedName,
                            Formats.Number(harvest.Entry.BedNumber));
                    ReminderLine(text, Hub.Tone.Good, Reminders.ReachText(harvest.Entry.ReachableBy));
                }
            });

        /// <summary>One line per patch carrying its bed count, never one row per bed: a house with sixteen
        /// unset beds across two patches would otherwise print sixteen near-identical lines. Beside the count,
        /// the button that opens that patch on the Garden page (only while the patch is discovered, so the
        /// Garden page has something to show), else the reach note.</summary>
        private static void DrawTimingUnknownGroup() =>
            ForEachPatch(Reminders.TimingUnknown, e => e, patch =>
            {
                var count = patch.Count();
                var line = Loc.Format(
                    count == 1 ? Strings.Reminders_TimingUnknownCollapsed_One : Strings.Reminders_TimingUnknownCollapsed_Other,
                    Formats.Number(count));
                var patchKey = patch.Key;
                if (!PatchDiscovery.Patches.Any(p => p.Key == patchKey))
                {
                    ReminderLine(line, Hub.Tone.Muted, Reminders.ReachText(patch.First().ReachableBy));
                    return;
                }
                Hub.Inline(line, Hub.Tone.Muted);
                Hub.Next();
                if (Hub.SmallButton(Strings.Reminders_OpenInGardenButton))
                {
                    RequestedPatchKey = patchKey;
                    RequestGardenTab = true;
                }
            });

        /// <summary>A reminder line, followed by who can reach it when the action needs house permission.</summary>
        private static void ReminderLine(string text, Hub.Tone tone, string? reach)
        {
            if (reach is null)
            {
                Hub.Text(text, tone);
                return;
            }
            Hub.Inline(text, tone);
            Hub.Next(Hub.Space.Xs);
            Hub.Inline(Loc.Format(Strings.Reminders_ReachSuffix, reach), Hub.Tone.Muted);
        }
    }
}
