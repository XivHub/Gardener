using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Gardener.Game;
using Gardener.Helpers;
using Gardener.Journal;
using Gardener.Localization;
using Gardener.Scheduler;
using Gardener.Scheduler.Tasks;
using XivHubPluginKit.Inventory;
using XivHubPluginKit.UI;

namespace Gardener.Windows
{
    /// <summary>
    /// The Garden page: one fold per discovered patch (already filtered to the plot the player is standing
    /// on), each with its sweep buttons and a table of its beds. Built entirely around the passive
    /// <see cref="GardenMemory"/> read: one row per bed number <c>1..BedCount()</c>, the game's own "Nth Bed"
    /// numbering, not a spatial index. A patch whose <see cref="GardenMemory.Read"/> came back empty says "no
    /// data for this patch", never eight empty beds: those are different facts.
    /// </summary>
    public partial class MainWindow
    {
        // Staged hours for each bed's "planted about N hours ago" control, keyed the same way the journal
        // itself is (patch + bed, never a character) so the widget survives a redraw.
        private static readonly Dictionary<(string PatchKey, int BedNumber), int> pendingEstimateHours = new();

        // Staged hours for the "set all planting times" popup, keyed by patch (never a character): one bulk
        // guess per patch, entered once and applied to every unset bed on it.
        private static readonly Dictionary<string, int> pendingSetAllHours = new();

        /// <summary>What a confirm popup's prose wraps at, unscaled.</summary>
        private const float ConfirmWrapWidth = 340f;

        private static void DrawGardenPage()
        {
            Hub.PageHeader(Strings.Garden_TabLabel, Strings.Garden_PageIntro);
            DrawSchedulerStatus();

            var patches = PatchDiscovery.Patches;
            if (patches.Count == 0)
                Hub.Text(Strings.Garden_NoPatches, Hub.Tone.Muted);

            var plot = PatchDiscovery.LastDiagnostics.CurrentPlot;

            // Consumed once per Draw() call regardless of whether a patch below matches, so a request for
            // a patch that has since gone undiscovered cannot pin the page or a fold.
            var requestedPatchKey = RequestedPatchKey;
            RequestedPatchKey = null;
            RequestGardenTab = false;

            foreach (var patch in patches)
            {
                // The meta says what needs doing, so a closed patch still answers it without opening.
                using var fold = Hub.Collapsible("patch-" + patch.Key, PatchLabel.Header(patch, plot),
                    Reminders.SummaryTextFor(patch.Key), startOpen: true, forceOpen: patch.Key == requestedPatchKey);
                if (!fold.Open)
                    continue;

                var states = GardenMemory.Read(patch);
                if (states.Count == 0)
                {
                    Hub.Text(Strings.Garden_NoDataForPatch, Hub.Tone.Muted);
                    continue;
                }

                var byBed = states.ToDictionary(s => s.BedNumber);
                DrawSweepButtons(patch);
                DrawPatchMetaLine(patch, byBed);
                DrawBedTable(patch, byBed);
            }

            DrawOrphans();

            if (patches.Count > 0)
                Hub.Hint(Strings.Garden_HarvestLagNote);
        }

        /// <summary>The running sweep: what it is doing and the Stop that ends it. Drawn whatever is blocking
        /// a new run, so a sweep in progress can always be stopped, and not at all when none is running.</summary>
        private static void DrawSchedulerStatus()
        {
            if (!SchedulerMain.Running)
                return;

            var bedText = SchedulerMain.CurrentBedNumber is { } bed ? Formats.Number(bed) : Strings.Sweep_NoActiveBed;
            using (Hub.Card("sweep-run"))
            using (var row = Hub.Row("sweep-run-row", Hub.Justify.Between))
            {
                using (row.Item())
                    Hub.Text(Loc.Format(Strings.Sweep_StatusRow,
                        GameWords.Action(SchedulerMain.CurrentKind!.Value), bedText, Formats.Number(SchedulerMain.Worklist.Count),
                        SchedulerMain.State), Hub.Tone.Warn);
                using (row.Item())
                    if (Hub.Secondary(Strings.Sweep_StopButton))
                        SchedulerMain.DisablePlugin("you clicked Stop.");
            }
        }

        /// <summary>"Tend all" / "Harvest all" / "Fertilize all" for one patch, each behind
        /// <see cref="Configuration.ConfirmBeforeRun"/>, replaced by <see cref="GardenerGuard.BlockingReason"/>
        /// when a sweep cannot start at all. <see cref="GardenerGuard.PermissionsWarning"/> shows above them
        /// regardless, since it is independent of whether a run can start.</summary>
        private static void DrawSweepButtons(Patch patch)
        {
            if (GardenerGuard.PermissionsWarning() is { } permissionsWarning)
                Hub.Notice(Hub.Tone.Warn, permissionsWarning);

            if (GardenerGuard.BlockingReason() is { } reason)
            {
                Hub.Text(reason, Hub.Tone.Muted);
                return;
            }

            // The window's one gold button is the tend sweep of the first patch that has beds due, never
            // every patch at once.
            var leadsTending = Reminders.DueToTend
                .Select(e => e.PatchKey)
                .FirstOrDefault(k => PatchDiscovery.Patches.Any(p => p.Key == k)) == patch.Key;

            using var id = ImRaii.PushId(patch.Key);
            using (var row = Hub.Row("sweeps"))
            {
                using (row.Item())
                    SweepButton(patch, SweepKind.Tend, leadsTending,
                        Loc.Format(Strings.Sweep_ConfirmTend, GameWords.Action(MenuKey.Care)));
                using (row.Item())
                    SweepButton(patch, SweepKind.Harvest, false,
                        Loc.Format(Strings.Sweep_ConfirmHarvest, GameWords.Action(MenuKey.Harvest)));
                using (row.Item())
                    SweepButton(patch, SweepKind.Fertilize, false,
                        Loc.Format(Strings.Sweep_ConfirmFertilize, GameWords.Action(MenuKey.SetFertilizer)));
            }
        }

        /// <summary>One sweep's button, and its confirm popup when <see cref="Configuration.ConfirmBeforeRun"/> is on.</summary>
        private static void SweepButton(Patch patch, SweepKind kind, bool primary, string confirmMessage)
        {
            var label = Loc.Format(Strings.Sweep_AllButton, GameWords.Action(kind)) + "##sweep-" + kind;
            // Popup identifier, not copy: BeginPopup never draws this string.
            var popupId = "confirm-sweep-" + kind;
            if (primary ? Hub.Primary(label) : Hub.Secondary(label))
            {
                if (Plugin.C.ConfirmBeforeRun)
                    ImGui.OpenPopup(popupId);
                else
                    SchedulerMain.EnablePlugin(kind, patch);
            }

            using var popup = ImRaii.Popup(popupId);
            if (!popup)
                return;
            ConfirmProse(confirmMessage);
            if (ConfirmButtons("confirm-sweep"))
                SchedulerMain.EnablePlugin(kind, patch);
        }

        /// <summary>
        /// A confirm popup's text. A popup sizes itself to its content, and wrapped text has nothing to wrap
        /// against, so the popup would shrink to the button row and stack the sentence into a narrow column;
        /// the spacer gives it a width first.
        /// </summary>
        private static void ConfirmProse(params string[] paragraphs)
        {
            ImGui.Dummy(new Vector2(Hub.Px(ConfirmWrapWidth), 0f));
            foreach (var p in paragraphs)
                Hub.Text(p);
        }

        /// <summary>The facts said once per patch rather than on every row: who last saw it and how long
        /// ago, how many beds still need a planting time (with a bulk setter for the common "I didn't watch
        /// it get planted" case), and the bed-order-verified note while it is still incomplete.</summary>
        private static void DrawPatchMetaLine(Patch patch, IReadOnlyDictionary<int, BedState> byBed)
        {
            var patchRecords = GardenJournal.ForPatch(patch.Key);

            var observedRecords = byBed.Values.Where(s => !s.IsEmpty)
                .Select(s => GardenJournal.Get(patch.Key, s.BedNumber))
                .Where(r => r?.LastSeenByCharacter is { Length: > 0 })
                .Select(r => r!)
                .ToList();
            if (observedRecords.Count > 0)
            {
                var observers = observedRecords.Select(r => r.LastSeenByCharacter!).Distinct().ToList();
                var oldest = observedRecords.Min(r => r.LastSeenAt);
                var ageHours = (DateTimeOffset.UtcNow - oldest).TotalHours;
                Hub.Hint(Loc.Format(Strings.Garden_LastSeenLine, TextList.And(observers), Formats.Number(ageHours, "F0")));
            }

            var unknownCount = patchRecords.Count(r => r.PlantedAt is null);
            if (unknownCount > 0)
            {
                using var row = Hub.Row("unknown-" + patch.Key);
                using (row.Item())
                    Hub.Text(Loc.Format(
                        unknownCount == 1 ? Strings.Garden_UnknownPlantingTimeCount_One : Strings.Garden_UnknownPlantingTimeCount_Other,
                        Formats.Number(unknownCount)), Hub.Tone.Muted);
                using (row.Item())
                {
                    if (Hub.SmallButton($"{Strings.Garden_SetAllPlantingTimesButton}##setall-{patch.Key}"))
                        ImGui.OpenPopup($"setall-{patch.Key}");
                    DrawSetAllPlantingTimesPopup(patch, patchRecords);
                }
            }

            if (BedTargeting.VerifiedBedCount(patch) < patch.Kind.BedCount())
                Hub.Hint(Loc.Format(Strings.Sweep_BedOrderVerified,
                    Formats.Number(BedTargeting.VerifiedBedCount(patch)), Formats.Number(patch.Kind.BedCount())));
        }

        private static void DrawSetAllPlantingTimesPopup(Patch patch, IReadOnlyList<BedRecord> patchRecords)
        {
            using var popup = ImRaii.Popup($"setall-{patch.Key}");
            if (!popup)
                return;

            ConfirmProse(Strings.Garden_SetAllPlantingTimesBody);
            if (!pendingSetAllHours.TryGetValue(patch.Key, out var hours))
                hours = 1;
            ImGui.SetNextItemWidth(Hub.Px(90));
            ImGui.InputInt($"##setAllHours-{patch.Key}", ref hours);
            pendingSetAllHours[patch.Key] = Math.Max(0, hours);

            if (!ConfirmButtons("setall-actions"))
                return;
            var plantedAt = DateTimeOffset.UtcNow - TimeSpan.FromHours(pendingSetAllHours[patch.Key]);
            foreach (var record in patchRecords.Where(r => r.PlantedAt is null))
            {
                record.PlantedAt = plantedAt;
                record.PlantedAtEstimated = true;
                record.PlantedAtUncertainty = null; // a hand-set guess replaces any transition anchor
                GardenJournal.Upsert(record);
            }
            pendingSetAllHours.Remove(patch.Key);
        }

        // ---- Bed table ----------------------------------------------------------------------

        /// <summary>Five columns: bed number, crop, a <see cref="StageIndicator"/> growth meter, one "when"
        /// sentence (<see cref="WhenCell"/>) and a remove-crop action. Hovering the crop or growth cell opens
        /// <see cref="DrawBedTooltip"/> for the facts too dense for every row: soil, exact wilt time,
        /// confidence, uncertainty and the last chat-observed condition.</summary>
        private static void DrawBedTable(Patch patch, IReadOnlyDictionary<int, BedState> byBed)
        {
            Hub.Column[] columns =
            [
                Hub.Column.Number(Strings.Garden_ColBed) with { Sortable = false },
                Hub.Column.Stretch(Strings.Garden_ColCrop, 4f) with { Sortable = false },
                Hub.Column.Fit(Strings.Garden_ColGrowth) with { Sortable = false },
                Hub.Column.Stretch(Strings.Garden_ColWhen, 5f) with { Sortable = false },
                Hub.Column.Fixed(30f),
            ];
            // Taller rows only when a crop carries the "(kept)" line under its name.
            var anyKept = byBed.Keys.Any(b => GardenJournal.Get(patch.Key, b)?.KeepUnharvested == true);

            using var card = Hub.Card("beds-" + patch.Key, padding: Hub.Space.Sm);
            using var t = Hub.Table("beds-" + patch.Key, columns, anyKept ? Hub.RowSize.Tall : Hub.RowSize.Normal);
            if (!t.Open)
                return;

            for (var bedNumber = 1; bedNumber <= patch.Kind.BedCount(); bedNumber++)
            {
                using var id = ImRaii.PushId(bedNumber);
                t.Row();
                t.Number(Formats.Number(bedNumber));
                if (!byBed.TryGetValue(bedNumber, out var state) || state.IsEmpty)
                {
                    t.Text(Strings.Common_Empty, Hub.Tone.Muted);
                    continue;
                }

                var record = GardenJournal.Get(patch.Key, bedNumber);
                // Computed once and passed down: Growth.HarvestWindow re-sorts the seed's calibration samples
                // on every call, and the tone, the "when" sentence and the tooltip all want the same answer.
                var window = record is { } forWindow ? Growth.HarvestWindow(forWindow) : default;
                var tone = BedTone(state, record, window);

                t.Text(SeedName(state.SeedRow), record?.KeepUnharvested == true ? Strings.Garden_KeptMarker : null, tone);
                if (t.TipDue())
                    DrawBedTooltip(bedNumber, state, record, window);
                if (record is { } keepRecord)
                    DrawKeepMenu(patch.Key, bedNumber, keepRecord);

                if (t.Cell())
                {
                    StageIndicator.Draw(state.Stage, Hub.Palette.Of(tone));
                    if (Hub.TipDue())
                        DrawBedTooltip(bedNumber, state, record, window);
                }

                WhenCell(t, patch.Key, bedNumber, state, record, window);

                if (t.Cell())
                    DrawRemoveCropButton(patch, state);
            }
        }

        /// <summary>Right-click menu on the crop name with the <see cref="BedRecord.KeepUnharvested"/> checkbox.</summary>
        private static void DrawKeepMenu(string patchKey, int bedNumber, BedRecord record)
        {
            using var menu = ImRaii.ContextPopupItem($"##keep-{patchKey}-{bedNumber}");
            if (!menu)
                return;
            var keep = record.KeepUnharvested;
            if (Hub.Checkbox(Strings.Garden_KeepCheckbox, ref keep))
            {
                record.KeepUnharvested = keep;
                GardenJournal.Upsert(record);
            }
        }

        /// <summary>The action column's control for an occupied bed, never part of a sweep: removing a crop
        /// is a single interaction rather than a worklist, so the only gate is the confirm, which names the
        /// seed being destroyed.</summary>
        private static void DrawRemoveCropButton(Patch patch, BedState state)
        {
            var name = SeedItems.ProduceName(state.SeedRow);
            if (Hub.IconButton("removecrop", FontAwesomeIcon.Trash, Loc.Format(Strings.Garden_RemoveButtonTooltip,
                    GameWords.Action(MenuKey.Dispose), Formats.Number(state.BedNumber), name), tint: Hub.Tone.Bad))
                ImGui.OpenPopup("confirm-remove");

            using var popup = ImRaii.Popup("confirm-remove");
            if (!popup)
                return;
            ConfirmProse(Loc.Format(Strings.RemoveCrop_ConfirmMessage, GameWords.Action(MenuKey.Dispose), name, Formats.Number(state.BedNumber)));
            if (ConfirmButtons("confirm-remove-actions", destructive: true))
                Task_RemoveCrop.TryEnqueue(patch, state.BedNumber, state.SeedRow);
        }

        /// <summary>Bed-state tone: withered or overdue is Bad, due to tend soon Warn, ready or mature Good,
        /// empty Muted. Colours both the crop name and the growth meter, so the two cells never disagree.</summary>
        private static Hub.Tone BedTone(BedState state, BedRecord? record, HarvestWindow window)
        {
            if (state.IsEmpty)
                return Hub.Tone.Muted;
            if (record?.ObservedWithered == true)
                return Hub.Tone.Bad;
            if (record is not null && window.Earliest is { } earliest && earliest <= DateTimeOffset.UtcNow)
                return Hub.Tone.Good;
            if (state.Maturity == Maturity.MatureCandidate)
                return Hub.Tone.Good;

            if (record is { } r && Growth.WiltsAt(r) is { } wa)
            {
                var now = DateTimeOffset.UtcNow;
                if (now >= wa)
                    return Hub.Tone.Bad; // already wilted; on the wither clock
                if (now >= wa - TimeSpan.FromHours(Plugin.C.WiltWarningHours))
                    return Hub.Tone.Warn; // due to tend soon
            }

            return Hub.Tone.Default;
        }

        /// <summary>The "When" column: exactly one whole sentence, in branch order. Withered and wilted take
        /// priority over ready, and ready over the harvest estimate, so a bed that needs tending is never
        /// upstaged by a stale estimate. Every timed branch speaks a duration rather than a clock time, which
        /// is what a gardener acts on; the exact window lives in <see cref="DrawBedTooltip"/>.</summary>
        private static void WhenCell(Hub.TableScope t, string patchKey, int bedNumber, BedState state, BedRecord? record, HarvestWindow window)
        {
            var (text, tone) = WhenSentence(state, record, window);
            if (text != null)
            {
                t.Text(text, tone);
                t.Tip(text);
                return;
            }

            // A record with no planting time: the cell is the control that sets one.
            if (!t.Cell())
                return;
            var popupId = $"setplant-{patchKey}-{bedNumber}";
            if (Hub.SmallButton($"{Strings.Garden_SetPlantingTimeButton}##setplant"))
                ImGui.OpenPopup(popupId);
            using var popup = ImRaii.Popup(popupId);
            if (popup)
            {
                Hub.Text(Strings.Garden_PlantingTimePopupHeading);
                DrawPlantedAtEstimate(patchKey, bedNumber, record!);
            }
        }

        /// <summary>The "When" sentence and its tone; null text when the bed has a record but no planting time, which the cell turns into a button.</summary>
        private static (string? Text, Hub.Tone Tone) WhenSentence(BedState state, BedRecord? record, HarvestWindow window)
        {
            if (record is not { } rec)
                return (Strings.Garden_WhenNotRecordedYet, Hub.Tone.Muted);
            if (rec.ObservedWithered)
                return (Strings.Garden_WhenWithered, Hub.Tone.Bad);
            if (rec.KeepUnharvested && state.Maturity == Maturity.MatureCandidate)
                return (Strings.Garden_WhenKept, Hub.Tone.Good);

            var now = DateTimeOffset.UtcNow;
            var wiltsAt = Growth.WiltsAt(rec);
            if (wiltsAt is { } wa && wa <= now)
                return Growth.WithersAt(rec) is { } withersAt && withersAt > now
                    ? (Loc.Format(Strings.Garden_WhenWiltedTendWithin, Phrases.Until(withersAt - now)), Hub.Tone.Bad)
                    : (Strings.Garden_WhenWiltedTendNow, Hub.Tone.Warn);

            if (window.Earliest is { } earliest && earliest <= now)
                return (Strings.Garden_WhenReadyNow, Hub.Tone.Good);
            if (state.Maturity == Maturity.MatureCandidate && window.Confidence == HarvestConfidence.Unknown)
                return (Strings.Garden_WhenMature, Hub.Tone.Good);
            if (wiltsAt is { } upcomingWilt && upcomingWilt <= now + TimeSpan.FromHours(Plugin.C.WiltWarningHours))
                return (Loc.Format(Strings.Garden_WhenTendWithin, Phrases.Until(upcomingWilt - now)), Hub.Tone.Warn);

            // Latest is still required, not merely unused: a window resolved with no latest edge is the same
            // "unknown" the tooltip prints a "?" for, and it belongs in the later branches.
            if (window.Confidence != HarvestConfidence.Unknown && window.Earliest is { } e && window.Latest is not null)
                return (Loc.Format(Strings.Garden_WhenReadyIn, Phrases.AboutUntil(e - now)), Hub.Tone.Default);

            return rec.PlantedAt is null ? (null, Hub.Tone.Default) : (Strings.Common_Unknown, Hub.Tone.Muted);
        }

        /// <summary>Every fact moved off the row: growth stage, soil, exact wilt time, the full harvest window
        /// with its confidence and anchor uncertainty, the last chat-observed crop condition, and who last
        /// saw the bed. A tooltip body rather than one joined string, so the crop-condition line keeps its
        /// own tone.</summary>
        private static void DrawBedTooltip(int bedNumber, BedState state, BedRecord? record, HarvestWindow window)
        {
            using var tip = Hub.TipBody();
            Hub.Inline(Loc.Format(Strings.Garden_BedTooltipHeading, Formats.Number(bedNumber)));
            Hub.Inline(state.Maturity switch
            {
                Maturity.MatureCandidate => Strings.Garden_StageMature,
                Maturity.Growing => Loc.Format(Strings.Garden_StageGrowing, Formats.Number(state.Stage)),
                _ => Strings.Common_Empty,
            });

            // Only ever known for a bed Gardener planted itself: nothing in the game's own read says what
            // soil a bed went in with, so a bed planted by hand shows no soil rather than a guess.
            if (record?.SoilItemId is { } soilItemId and not 0)
                Hub.Inline(ItemSheet.Name(soilItemId));

            if (record is not { } rec)
                return;

            if (Growth.WiltsAt(rec) is { } wiltsAt)
                Hub.Inline(Formats.LocalDateTime(wiltsAt.ToLocalTime()));

            if (window.Confidence != HarvestConfidence.Unknown)
            {
                var confidenceText = HarvestConfidenceText(window);
                var when = window.Earliest is { } e && window.Latest is { } l
                    ? Loc.Format(Strings.Garden_HarvestWindowRange, Formats.LocalDateTime(e.ToLocalTime()), Formats.LocalTime(l.ToLocalTime()))
                    : Strings.Garden_HarvestWindowUnknown;
                // A hand-set estimate already reads as "estimated" via HarvestConfidenceText, so this never
                // doubles up with it: AnchorUncertainty is null exactly when the estimate widget last wrote PlantedAt.
                Hub.Inline(window.AnchorUncertainty is { } anchorUncertainty
                    ? Loc.Format(Strings.Garden_HarvestWindowLineWithUncertainty, when, confidenceText, FormatUncertainty(anchorUncertainty))
                    : Loc.Format(Strings.Garden_HarvestWindowLine, when, confidenceText));
            }

            Hub.Inline(rec.KeepUnharvested ? Strings.Garden_KeptTooltip : Strings.Garden_KeepHint, Hub.Tone.Muted);

            // The most recent TALK_* sentence chat has echoed for this bed (see CropChatState): the only
            // source for wilted and true harvest-readiness the bed menu itself never offers. An unobserved
            // condition prints nothing, rather than implying healthy.
            if (rec.LastObservedCropState is { } cropState && rec.LastObservedCropStateAt is { } observedAt)
            {
                // Gardener's own one-word crop-condition summary, not GardenMenuText's TALK_* sentence: the
                // do-not-translate register does not apply here. An unclassified MenuKey (the default arm)
                // falls back to the raw enum name, which it does.
                var (text, tone) = cropState switch
                {
                    MenuKey.TalkVigorous => (Strings.Garden_CropVigorous, Hub.Tone.Good),
                    MenuKey.TalkDepressed => (Strings.Garden_CropWilted, Hub.Tone.Warn),
                    MenuKey.TalkRipe => (Strings.Garden_CropRipe, Hub.Tone.Good),
                    MenuKey.TalkDead => (Strings.Garden_CropWithered, Hub.Tone.Bad),
                    MenuKey.TalkNone => (Strings.Garden_CropEmpty, Hub.Tone.Muted),
                    _ => (cropState.ToString(), Hub.Tone.Muted),
                };
                var agoHours = (DateTimeOffset.UtcNow - observedAt).TotalHours;
                Hub.Inline(Loc.Format(Strings.Garden_CropStateAge, text, Formats.Number(agoHours, "F0")), tone);
            }

            if (rec.LastSeenByCharacter is { Length: > 0 } observer)
            {
                var agoHours = (DateTimeOffset.UtcNow - rec.LastSeenAt).TotalHours;
                Hub.Inline(Loc.Format(Strings.Garden_SeenBy, observer, Formats.Number(agoHours, "F0")));
            }
        }

        /// <summary>A duration in the unit its magnitude deserves: seconds for a transition caught within the
        /// same poll, hours for one caught only after a long absence.</summary>
        private static string FormatUncertainty(TimeSpan span)
        {
            if (span.TotalMinutes < 1)
                return Loc.Format(Strings.Garden_UncertaintySeconds, Formats.Number(span.TotalSeconds, "F0"));
            if (span.TotalHours < 1)
                return Loc.Format(Strings.Garden_UncertaintyMinutes, Formats.Number(span.TotalMinutes, "F0"));
            return Loc.Format(Strings.Garden_UncertaintyHours, Formats.Number(span.TotalHours, "F1"));
        }

        private static void DrawPlantedAtEstimate(string patchKey, int bedNumber, BedRecord record)
        {
            var key = (patchKey, bedNumber);
            if (!pendingEstimateHours.TryGetValue(key, out var hours))
                hours = 1;

            ImGui.SetNextItemWidth(Hub.Px(90));
            ImGui.InputInt("##estimateHours", ref hours);
            hours = Math.Max(0, hours);
            pendingEstimateHours[key] = hours;

            Hub.Next();
            if (!Hub.Secondary(Loc.Format(Strings.Garden_PlantedHoursAgoButton, Formats.Number(hours)) + "##setEstimate"))
                return;
            record.PlantedAt = DateTimeOffset.UtcNow - TimeSpan.FromHours(hours);
            record.PlantedAtEstimated = true;
            record.PlantedAtUncertainty = null; // a hand-set guess replaces any transition anchor
            GardenJournal.Upsert(record);
            pendingEstimateHours.Remove(key);
            // The estimate is a one-shot: leaving the popup open after the write reads as though nothing
            // happened and invites a second click that sets the time again from a stale box.
            ImGui.CloseCurrentPopup();
        }

        // ---- Orphans ------------------------------------------------------------------------

        /// <summary>
        /// Journal records for the house the player is standing in whose patch is not among those discovery
        /// just found: the patch went into storage (which freezes its timers and drops it from discovery) or
        /// was moved; the two look the same from here. Never lists a record for another house: without a live
        /// patch list to compare against, "not found" and "not looked at" are indistinguishable.
        /// </summary>
        private static void DrawOrphans()
        {
            if (HouseKey.Current() is not { } house)
                return;

            var houseKey = house.KeyString();
            var orphans = GardenJournal.Orphans(PatchDiscovery.Patches.Select(p => p.Key))
                .Where(r => r.PatchKey.StartsWith(houseKey + ":", StringComparison.Ordinal))
                .OrderBy(r => r.PatchKey).ThenBy(r => r.BedNumber)
                .ToList();
            if (orphans.Count == 0)
                return;

            using var card = Hub.Card("orphans");
            Hub.Text(Loc.Format(Strings.Garden_OrphansHeader, Formats.Number(orphans.Count)), Hub.Tone.Warn);
            Hub.Hint(Strings.Garden_OrphansNote);
            foreach (var orphan in orphans)
            {
                using var id = ImRaii.PushId($"{orphan.PatchKey}-{orphan.BedNumber}");
                using var row = Hub.Row("orphan", Hub.Justify.Between);
                using (row.Item())
                    Hub.Text(Loc.Format(Strings.Garden_OrphanLine, PatchLabel.FromKey(orphan.PatchKey),
                        Formats.Number(orphan.BedNumber), SeedName(orphan.SeedRow)));
                using (row.Item())
                    if (Hub.SmallButton(Strings.Garden_ForgetButton))
                        GardenJournal.Remove(orphan.PatchKey, orphan.BedNumber);
            }
        }

        private static string SeedName(ushort row)
        {
            var produceItemId = SeedItems.ProduceItemForRow(row);
            return produceItemId is { } id
                ? ItemSheet.Name(id)
                : Loc.Format(Strings.Garden_UnresolvedSeedRow, Formats.Number(row));
        }

        /// <summary>Shared by the "when" tooltip and the Reminders page so the four confidence words carry one key set.</summary>
        private static string HarvestConfidenceText(HarvestWindow window) => window.Confidence switch
        {
            HarvestConfidence.Estimated => Strings.Harvest_ConfidenceEstimated,
            HarvestConfidence.Bundled => Strings.Harvest_ConfidenceBundled,
            HarvestConfidence.Calibrated => Loc.Format(Strings.Harvest_ConfidenceObserved, Formats.Number(window.SampleCount)),
            _ => Strings.Common_Unknown,
        };
    }
}
