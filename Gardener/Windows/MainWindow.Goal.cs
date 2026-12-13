using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Gardener.Game;
using Gardener.Helpers;
using Gardener.Journal;
using Gardener.Localization;
using Gardener.Planner;
using Gardener.Scheduler;
using XivHubPluginKit.Inventory;
using XivHubPluginKit.UI;

namespace Gardener.Windows
{
    /// <summary>
    /// The Goal page: pick a produce, and Gardener works out the cheapest route to it
    /// (<see cref="GoalRoute.Solve"/>) and which step the player is on (<see cref="GoalProgress.Evaluate"/>).
    /// </summary>
    public partial class MainWindow
    {
        // Which goal step the page has already opened, so the fold opens once when a step becomes current
        // rather than every frame, which would take the fold away from the player.
        private static int? autoExpandedGoalStep;

        // Whether the picker shows over the current goal rather than the step list: toggled by "Pick
        // something else", a fresh goal choice and "Clear goal". The search text survives across draws.
        private static bool goalPickerOpen;
        private static string goalPickerSearch = string.Empty;

        // GoalRoute.Solve's fixpoint relaxation is cheap but not free, and both the current goal and the
        // "quickest from what you hold" picks call it; cached by reference against SeedInventory.Counts()'
        // own once-a-second cache, plus the goal row, the soil settings and the resolved GardenCapacity, so
        // neither reruns every frame nor goes stale when the player walks from a one-patch house to a
        // two-patch one.
        private static IReadOnlyDictionary<uint, int>? goalPlanHeldCache;
        private static (uint Row, SoilPreference Cross, SoilPreference Yield, GardenCapacity Capacity) goalPlanKeyCache;
        private static GoalPlan? goalPlanCache;
        private static IReadOnlyDictionary<uint, int>? quickPicksHeldCache;
        private static GardenCapacity quickPicksCapacityCache;
        private static List<(uint Row, GoalPlan Plan)> quickPicksCache = new();

        private static void DrawGoalPage()
        {
            Hub.PageHeader(Strings.Goal_TabLabel, Strings.Goal_PageIntro);
            DrawSchedulerStatus();

            var held = SeedInventory.Counts();
            var goalRow = GardenJournal.GoalSeedRow;
            if (goalRow == 0 || goalPickerOpen)
            {
                DrawGoalPicker(goalRow, held);
                return;
            }

            DrawCurrentGoal(goalRow);

            var heldGoalCount = held.GetValueOrDefault(goalRow);
            if (heldGoalCount > 0)
                DrawGoalAlreadyMet(goalRow, heldGoalCount);
            else if (SeedTable.Gatherable(goalRow) == true)
                DrawGoalNoCrossbreedNeeded(goalRow);
            else if (GetOrSolveGoalPlan(goalRow, held) is { } plan)
                DrawGoalPlanBody(plan, held);
            else
                DrawGoalNoRoute(goalRow);
        }

        private static void DrawCurrentGoal(uint goalRow)
        {
            using var card = Hub.Card("goal-current");
            using var row = Hub.Row("goal-current-row", Hub.Justify.Between);
            using (row.Item())
                Hub.Text(Loc.Format(Strings.Goal_CurrentGoal, SeedItems.ProduceName(goalRow)));
            using (row.Item())
            {
                if (Hub.Secondary(Strings.Goal_PickSomethingElseButton))
                {
                    goalPickerOpen = true;
                    goalPickerSearch = string.Empty;
                }
                Hub.Next();
                if (Hub.Quiet(Strings.Goal_ClearGoalButton))
                {
                    GardenJournal.GoalSeedRow = 0;
                    autoExpandedGoalStep = null;
                }
            }
        }

        /// <summary><see cref="GoalRoute.Solve"/> runs a fixpoint relaxation over the whole cross table; cached
        /// by (goal row, soil preferences, resolved <see cref="GardenCapacity"/>) plus a held-dictionary
        /// reference check, so it reruns only when one of those changes, never every frame.</summary>
        private static GoalPlan? GetOrSolveGoalPlan(uint goalRow, IReadOnlyDictionary<uint, int> held)
        {
            var capacity = PatchCapacity.Current();
            var key = (Row: goalRow, Cross: Plugin.C.SoilForCross, Yield: Plugin.C.SoilForYield, Capacity: capacity);
            if (key == goalPlanKeyCache && ReferenceEquals(held, goalPlanHeldCache))
                return goalPlanCache;

            var plan = GoalRoute.Solve(goalRow, held, key.Cross, key.Yield, capacity);
            goalPlanKeyCache = key;
            goalPlanHeldCache = held;
            goalPlanCache = plan;
            return plan;
        }

        // ---- Picker -------------------------------------------------------------------------

        /// <summary>The picker: search plus every outdoor seed by produce name, tagged with how it is obtained.
        /// Doubles as the empty state (no goal set) and the "Pick something else" view (goal set); the intro
        /// and quick picks show only in the empty case.</summary>
        private static void DrawGoalPicker(uint currentGoal, IReadOnlyDictionary<uint, int> held)
        {
            if (currentGoal == 0)
            {
                Hub.Text(Strings.Goal_PickerIntro);
                DrawQuickPicks(held);
            }

            Hub.Section(Strings.Goal_PickerHeader);
            Hub.Search("goalSearch", Strings.Goal_PickerSearchHint, ref goalPickerSearch, ImGui.GetContentRegionAvail().X, 64);

            var rows = Sheets.GardeningSeedSheet
                .Where(s => s.RowId != 0 && !s.IsPlantPotFlowerSeed)
                .Select(s => s.RowId)
                .OrderBy(SeedItems.ProduceName)
                .ToList();

            using var scroll = Hub.Scroll("goalPickerList", MathF.Max(Hub.Px(220), ImGui.GetContentRegionAvail().Y));
            foreach (var row in rows)
            {
                var produceName = SeedItems.ProduceName(row);
                if (goalPickerSearch.Length > 0 && produceName.IndexOf(goalPickerSearch, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (Hub.ListItem($"##goalpick-{row}", produceName, PickerTag(row), row == currentGoal))
                {
                    GardenJournal.GoalSeedRow = row;
                    autoExpandedGoalStep = null;
                    goalPickerOpen = false;
                }
            }
        }

        /// <summary>"you can buy or gather this" / "crossbreed only" / "no crossbreed data, see Settings": the
        /// third covers both a row absent from the bundle and one present but missing its cross data, since
        /// either way the picker has nothing to route from.</summary>
        private static string PickerTag(uint row)
        {
            if (SeedTable.Gatherable(row) == true)
                return Strings.Goal_TagGatherable;
            if (SeedTable.CrossableTargets.Contains(row))
                return Strings.Goal_TagCrossbreedOnly;
            return Strings.Goal_TagNoCrossData;
        }

        /// <summary>The three cheapest cross-only goals reachable from what is held, ranked by
        /// <see cref="GoalPlan.BestCaseDuration"/>, which is what "quickest" promises. Cached like
        /// <see cref="GetOrSolveGoalPlan"/>, since it runs <see cref="GoalRoute.Solve"/> once per crossable target.</summary>
        private static void DrawQuickPicks(IReadOnlyDictionary<uint, int> held)
        {
            var capacity = PatchCapacity.Current();
            if (!ReferenceEquals(held, quickPicksHeldCache) || capacity != quickPicksCapacityCache)
            {
                var found = new List<(uint Row, GoalPlan Plan)>();
                foreach (var row in SeedTable.CrossableTargets)
                {
                    if (SeedTable.Gatherable(row) == true)
                        continue;
                    if (GoalRoute.Solve(row, held, Plugin.C.SoilForCross, Plugin.C.SoilForYield, capacity) is { } plan)
                        found.Add((row, plan));
                }
                quickPicksCache = found.OrderBy(f => f.Plan.BestCaseDuration).Take(3).ToList();
                quickPicksHeldCache = held;
                quickPicksCapacityCache = capacity;
            }

            if (quickPicksCache.Count == 0)
                return;

            Hub.Text(Strings.Goal_QuickPicksHeader, Hub.Tone.Muted);
            using var picks = Hub.Row("quickpicks");
            foreach (var (row, _) in quickPicksCache)
                using (picks.Item())
                    if (Hub.Secondary($"{SeedItems.ProduceName(row)}##quickpick-{row}"))
                    {
                        GardenJournal.GoalSeedRow = row;
                        autoExpandedGoalStep = null;
                    }
        }

        // ---- Goals with no route to walk ------------------------------------------------------

        private static void DrawGoalAlreadyMet(uint goalRow, int heldCount)
        {
            Hub.Text(Loc.Format(Strings.Goal_AlreadyHold, Formats.Number(heldCount), SeedItems.SeedItemName(goalRow)), Hub.Tone.Good);

            var growHours = SeedTable.Grow(goalRow);
            if (growHours is null)
            {
                Hub.Text(Strings.Goal_GrowTimeUnknown, Hub.Tone.Muted);
                return;
            }

            var days = growHours.Value > 48
                ? Phrases.AboutDays(Math.Round(growHours.Value / 24.0))
                : Phrases.AboutHours(Math.Round((double)growHours.Value));
            var yields = SeedTable.Yields(goalRow);
            Hub.Text(Loc.Format(Strings.Goal_AlreadyMetPlan, GardeningItems.SoilName(SoilFamily.Shroud, 3), days,
                Phrases.OneNumberOrRange(yields?.Crop), SeedItems.ProduceName(goalRow), Phrases.OneNumberOrRange(yields?.Seed)));

            var seedTiers = yields?.Seed;
            if (seedTiers is { Length: > 0 } && seedTiers.All(y => y == seedTiers[0]))
                Hub.Text(seedTiers[0] switch
                {
                    0 => Strings.Goal_SeedReturnNone,
                    1 => Strings.Goal_SeedReturnOne,
                    _ => Loc.Format(Strings.Goal_SeedReturnMany, Formats.Number(seedTiers[0])),
                });
        }

        private static void DrawGoalNoCrossbreedNeeded(uint goalRow)
        {
            Hub.Text(Loc.Format(Strings.Goal_NoCrossbreedNeeded, SeedItems.ProduceName(goalRow)));
            var sources = SeedTable.Sources(goalRow);
            Hub.Text(sources.Count > 0
                ? Loc.Format(Strings.Goal_SourcesWhere, string.Join("; ", sources))
                : Strings.Goal_SourcesNotRecorded, Hub.Tone.Muted);
        }

        private static void DrawGoalNoRoute(uint goalRow)
        {
            Hub.Text(Loc.Format(Strings.Goal_NoRouteCannotGrow, SeedItems.ProduceName(goalRow)));
            Hub.Text(Strings.Goal_NoRouteNoParentPair);
            Hub.Text(Strings.Goal_NoRouteCheckSettings, Hub.Tone.Muted);
        }

        // ---- The route ---------------------------------------------------------------------

        /// <summary>
        /// The step list plus the current step's detail and handoff. <see cref="GoalProgress.Evaluate"/> needs
        /// a live snapshot when the player is at a discovered patch, and the journal's cached
        /// <c>SeedRow</c> / <c>LastSeenStage</c> otherwise. The away-from-garden and never-seen-a-garden
        /// states are said above everything else, so the player never reads a stale guess as live.
        /// </summary>
        private static void DrawGoalPlanBody(GoalPlan plan, IReadOnlyDictionary<uint, int> held)
        {
            var patches = PatchDiscovery.Patches;
            IReadOnlyList<BedState> beds;
            DateTimeOffset? observedAt;
            var atGarden = patches.Count > 0;

            if (atGarden)
            {
                beds = patches.SelectMany(GardenMemory.Read).ToList();
                observedAt = DateTimeOffset.UtcNow;
            }
            else if (GardenJournal.AllRecords is { Count: > 0 } records)
            {
                beds = records
                    .Select(r => new BedState(r.PatchKey, r.BedNumber, r.SeedRow, r.LastSeenStage, 0, 0, 0, r.LastSeenAt))
                    .ToList();
                observedAt = records.Max(r => r.LastSeenAt);
                Hub.Notice(Hub.Tone.Info, Strings.Goal_NotAtGarden + " " + Loc.Format(Strings.Goal_LastVisitAge, GoalAgePhrase(observedAt.Value)));
            }
            else
            {
                Hub.Notice(Hub.Tone.Info, Strings.Goal_NeverSeenGarden);
                beds = Array.Empty<BedState>();
                observedAt = null;
            }

            var status = GoalProgress.Evaluate(plan, held, beds, observedAt);

            var totalSteps = plan.Steps.Max(s => s.Number);
            var currentNumber = plan.Steps[status.CurrentStepIndex].Number;
            Hub.Text(Loc.Format(Strings.Goal_StepProgress, Formats.Number(currentNumber), Formats.Number(totalSteps)));
            var bestCase = plan.BestCaseDuration;
            var bestCaseDuration = bestCase.TotalHours > 48
                ? Phrases.Days(Math.Round(bestCase.TotalDays))
                : Phrases.Hours(Math.Round(bestCase.TotalHours));
            Hub.Hint(Loc.Format(Strings.Goal_RouteSummary, Formats.Number(totalSteps), bestCaseDuration, Formats.Number(plan.PeakBeds)));

            foreach (var warning in plan.Warnings)
                Hub.Text(warning, Hub.Tone.Warn);

            var groups = plan.Steps
                .Select((step, index) => (Step: step, Index: index))
                .GroupBy(x => x.Step.Number)
                .OrderBy(g => g.Key);
            foreach (var group in groups)
                DrawGoalStepGroup(group.Key, group.ToList(), status, plan, atGarden, held);
        }

        private static void DrawGoalStepGroup(
            int number, List<(GoalStep Step, int Index)> members, GoalStatus status, GoalPlan plan, bool atGarden,
            IReadOnlyDictionary<uint, int> held)
        {
            var isCurrent = members.Any(m => m.Index == status.CurrentStepIndex);
            var allDone = members.All(m => status.Steps[m.Index].Status == GoalStepStatus.Done);

            // A step opens once, on the frame it becomes current: its detail and handoff live inside, and which
            // step is current moves as the player makes progress. Forcing it open every frame would take the
            // fold away from the player, so it fires on the transition and the player owns it from then on.
            var openNow = isCurrent && autoExpandedGoalStep != number;
            if (openNow)
                autoExpandedGoalStep = number;

            var marker = isCurrent ? Strings.Goal_MarkerNow : allDone ? Strings.Goal_MarkerDone : null;
            using var fold = Hub.Collapsible("goalstep-" + number, Loc.Format(Strings.Goal_StepHeader, Formats.Number(number), members[0].Step.Title),
                marker, forceOpen: openNow, metaTone: isCurrent ? Hub.Tone.Gold : Hub.Tone.Good);
            if (!fold.Open)
                return;

            foreach (var (step, index) in members)
                DrawGoalStepBody(step, status.Steps[index], isCurrent, held);
            if (isCurrent)
                DrawGoalCurrentStepDetail(plan, members, status, atGarden, held);
        }

        /// <summary>Body text mutes once a step is behind or ahead of the current one; the current step always
        /// reads at full strength. An <see cref="ObtainStep"/> renders its need-vs-held line live from typed
        /// fields rather than baked-in <see cref="GoalStep.Body"/> text, since the held count moves every frame
        /// and <see cref="GoalRoute.Solve"/> runs only once; a <see cref="CrossStep"/> renders each
        /// <see cref="GoalSection"/> under its own muted heading.</summary>
        private static void DrawGoalStepBody(GoalStep step, GoalStepProgress progress, bool isCurrent, IReadOnlyDictionary<uint, int> held)
        {
            var tone = isCurrent || progress.Status != GoalStepStatus.NotStarted ? Hub.Tone.Default : Hub.Tone.Muted;

            if (step is ObtainStep obtain)
            {
                var heldCount = held.GetValueOrDefault(obtain.SeedRow);
                Hub.Text(Loc.Format(Strings.Goal_ObtainNeedAndHeld,
                    Formats.Number(obtain.Needed), SeedItems.SeedItemName(obtain.SeedRow), Formats.Number(heldCount)),
                    heldCount >= obtain.Needed ? Hub.Tone.Good : Hub.Tone.Default);
                foreach (var section in obtain.Body)
                    Indented(() =>
                    {
                        foreach (var line in section.Lines)
                            Hub.Text(line, Hub.Tone.Muted);
                    });
            }
            else
            {
                foreach (var section in step.Body.Where(s => s.Lines.Length > 0))
                {
                    Hub.Caption(SectionHeading(section.Kind));
                    Indented(() =>
                    {
                        foreach (var line in section.Lines)
                            Hub.Text(line, tone);
                    });
                }
            }

            foreach (var note in step.Notes)
                Hub.Text(note, Hub.Tone.Muted);

            var (text, statusTone) = StatusLine(step, progress, held);
            Hub.Text(text, statusTone);
        }

        private static void Indented(Action draw)
        {
            ImGui.Indent();
            draw();
            ImGui.Unindent();
        }

        /// <summary>The heading for one <see cref="GoalSectionKind"/>: every <see cref="CrossStep"/> section but
        /// <see cref="GoalSectionKind.Obtain"/>, which an <see cref="ObtainStep"/> renders inline instead.</summary>
        private static string SectionHeading(GoalSectionKind kind) => kind switch
        {
            GoalSectionKind.Plant => Strings.Goal_SectionPlant,
            GoalSectionKind.Odds => Strings.Goal_SectionOdds,
            GoalSectionKind.Sizing => Strings.Goal_SectionSizing,
            GoalSectionKind.Care => Strings.Goal_SectionCare,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unhandled GoalSectionKind"),
        };

        /// <summary>The status line, chosen by <see cref="GoalStepProgress.Status"/> and, for the growing
        /// statuses, by the window's confidence and how close its bed is to wilting or withering.</summary>
        private static (string Text, Hub.Tone Tone) StatusLine(GoalStep step, GoalStepProgress progress, IReadOnlyDictionary<uint, int> held)
        {
            switch (progress.Status)
            {
                case GoalStepStatus.Done:
                    var doneText = step switch
                    {
                        ObtainStep o => Loc.Format(Strings.Goal_StepDoneWithSeed, Formats.Number(held.GetValueOrDefault(o.SeedRow)), SeedItems.SeedItemName(o.SeedRow)),
                        CrossStep c => Loc.Format(Strings.Goal_StepDoneWithSeed, Formats.Number(held.GetValueOrDefault(c.TargetRow)), SeedItems.SeedItemName(c.TargetRow)),
                        _ => Strings.Goal_StepDonePlain,
                    };
                    return (doneText, Hub.Tone.Good);

                case GoalStepStatus.AttemptUnresolved:
                    return (Loc.Format(Strings.Goal_AttemptUnresolved, Formats.Number(progress.BedNumber ?? 0)), Hub.Tone.Default);

                case GoalStepStatus.CrossedAndGrowing:
                    return GrowingStatusLine(progress);

                default:
                    return (progress.Blocker ?? Strings.Goal_NotStarted, Hub.Tone.Default);
            }
        }

        private static (string Text, Hub.Tone Tone) GrowingStatusLine(GoalStepProgress progress)
        {
            var bedNumberText = Formats.Number(progress.BedNumber ?? 0);
            var record = progress.PatchKey is { } key && progress.BedNumber is { } bn ? GardenJournal.Get(key, bn) : null;

            if (record is null || progress.Window is not { Confidence: not HarvestConfidence.Unknown } window)
                return (Loc.Format(Strings.Goal_GrowingUnknownTiming, bedNumberText), Hub.Tone.Default);

            var now = DateTimeOffset.UtcNow;
            var earliest = window.Earliest;
            if (earliest is { } e0 && now >= e0)
                return (Loc.Format(Strings.Goal_ReadyToHarvest, bedNumberText), Hub.Tone.Good);

            var wiltsAt = Growth.WiltsAt(record);
            if (wiltsAt is { } wa && now >= wa)
            {
                // Already wilted. Growth.WithersAt is null once the bed reads mature (stage 4, never withers)
                // or wilt data is missing, either of which means there is no real deadline to warn about.
                if (Growth.WithersAt(record) is { } withersAt && now < withersAt)
                    return (Loc.Format(Strings.Goal_WiltedTendBeforeWithers, bedNumberText), Hub.Tone.Bad);
            }
            else if (wiltsAt is { } wiltDeadline && wiltDeadline - now <= TimeSpan.FromHours(6))
            {
                var hoursLeft = Math.Max(0, (int)Math.Ceiling((wiltDeadline - now).TotalHours));
                var template = hoursLeft == 1 ? Strings.Goal_TendWithinHours_One : Strings.Goal_TendWithinHours_Other;
                return (Loc.Format(template, bedNumberText, Formats.Number(hoursLeft)), Hub.Tone.Warn);
            }

            if (earliest is not { } e)
                return (Loc.Format(Strings.Goal_GrowingNoEarliest, bedNumberText), Hub.Tone.Default);

            var remaining = e - now;
            var remainingPhrase = remaining.TotalHours > 48 ? Phrases.Days(Math.Round(remaining.TotalDays)) : Phrases.Hours(Math.Round(remaining.TotalHours));
            // Two whole sentences rather than a ", estimated" suffix: a trailing comma-clause does not compose
            // in Spanish, so the confidence picks a different key.
            var timeLeftTemplate = window.Confidence == HarvestConfidence.Estimated
                ? Strings.Goal_GrowingTimeLeftEstimated
                : Strings.Goal_GrowingTimeLeft;
            return (Loc.Format(timeLeftTemplate, bedNumberText, remainingPhrase), Hub.Tone.Default);
        }

        // ---- The current step's planting ------------------------------------------------------

        /// <summary>The pair strip, soil check and handoff for the one step in progress, the only step whose
        /// planting detail matters now. Draws nothing for an obtain step, since there is no bed to plant yet.</summary>
        private static void DrawGoalCurrentStepDetail(
            GoalPlan plan, List<(GoalStep Step, int Index)> members, GoalStatus status, bool atGarden,
            IReadOnlyDictionary<uint, int> held)
        {
            var crossStep = members.Select(m => m.Step).OfType<CrossStep>().FirstOrDefault();
            if (crossStep is null)
                return;

            if (!atGarden)
            {
                Hub.Text(Strings.Goal_StandAtGardenSeeBeds, Hub.Tone.Muted);
                Hub.Text(Strings.Goal_StandAtGardenPlantHandoff, Hub.Tone.Muted);
                return;
            }

            if (MissingSeedForHandoff(crossStep, held) is { } missing)
            {
                Hub.Text(missing, Hub.Tone.Muted);
                return;
            }

            // A fill step needs both soils: the yield soil for the parent beds and the cross soil for the beds
            // planted against them.
            var bag = Bags.Scan();
            var crossSoilItem = GardeningItems.BestSoil(Plugin.C.SoilForCross, bag);
            var yieldSoilItem = GardeningItems.BestSoil(Plugin.C.SoilForYield, bag);
            foreach (var (preference, resolved) in new[] { (Plugin.C.SoilForCross, crossSoilItem), (Plugin.C.SoilForYield, yieldSoilItem) })
            {
                if (resolved is not null)
                    continue;
                var reason = GardeningItems.SoilUnavailable(preference) ?? Strings.Goal_NoSoilForStepFallback;
                Hub.Text(reason, Hub.Tone.Warn);
                if (preference != SoilPreference.Fixed)
                    Hub.Text(Loc.Format(Strings.Goal_MineHint, SoilSources.Where(SoilFamilyForPreference(preference), 3)), Hub.Tone.Muted);
                return;
            }

            // The seed the cross is meant to produce, not either parent: the planner is asked what to lay out
            // to obtain it. Patches in a stable order: discovery order is not stable frame to frame, and the
            // per-patch split must not reshuffle under the player's cursor.
            var targetSeed = (ushort)crossStep.TargetRow;
            var patches = PatchDiscovery.Patches.OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
            var split = CrossPlanner.PlanFillStepAcross(targetSeed, crossStep.Beds, patches, GardenMemory.Read, bag);

            Hub.Section(Strings.Goal_PlantsIntoHeader);
            foreach (var warning in split.Warnings)
                Hub.Text(warning, Hub.Tone.Warn);

            if (split.Patches.Count == 0)
            {
                Hub.Text(Strings.Goal_CannotFitStep, Hub.Tone.Muted);
                return;
            }

            // One gold button: the nearest reachable patch's. Every other patch gets a plain button, or the
            // reason it is out of reach.
            var playerPosition = Plugin.ObjectTable.LocalPlayer?.Position;
            var nearestReachableKey = split.Patches
                .Where(p => GardenerGuard.ReachBlockingReason(p.Patch) is null)
                .OrderBy(p => playerPosition is { } pos ? Vector3.Distance(pos, p.Patch.Center) : float.PositiveInfinity)
                .Select(p => (string?)p.Patch.Key)
                .FirstOrDefault();

            var plotIndex = PatchDiscovery.LastDiagnostics.CurrentPlot;
            var multiplePatches = split.Patches.Count > 1;

            foreach (var layout in split.Patches)
            {
                using var id = ImRaii.PushId(layout.Patch.Key);
                using (Hub.Card("goal-patch", raised: false, padding: Hub.Space.Md, fill: Hub.Palette.Raised))
                {
                    using (var row = Hub.Row("goal-patch-head", Hub.Justify.Between))
                    {
                        using (row.Item())
                            Hub.Text(PatchLabel.Header(layout.Patch, plotIndex));
                        using (row.Item())
                            Hub.Caption(layout.Pairs == 1
                                ? Loc.Format(Strings.Goal_PatchPairCount_One, Formats.Number(layout.Pairs))
                                : Loc.Format(Strings.Goal_PatchPairCount_Other, Formats.Number(layout.Pairs)));
                    }

                    // The beds this patch plants, as pills: gold for a bed to plant, muted for one that already holds its parent.
                    var first = true;
                    foreach (var step in layout.Plan.Steps.OrderBy(s => s.BedNumber))
                    {
                        if (!first)
                            Hub.Next(Hub.Space.Xs);
                        first = false;
                        var plantHere = layout.Plan.ExpectedTargets.ContainsKey(step.BedNumber);
                        Hub.Pill(Loc.Format(plantHere ? Strings.Goal_PairBedPlantHere : Strings.Goal_PairBedExisting,
                            Formats.Number(step.BedNumber), SeedItems.ProduceName(step.SeedRow)), plantHere ? Hub.Tone.Gold : Hub.Tone.Muted);
                    }

                    foreach (var warning in layout.Plan.Warnings)
                        Hub.Text(warning, Hub.Tone.Warn);

                    var otherBedsWaiting = split.Patches.Where(p => p.Patch.Key != layout.Patch.Key).Sum(p => p.Plan.Steps.Count);
                    DrawGoalHandoff(layout, layout.Patch.Key == nearestReachableKey, multiplePatches, otherBedsWaiting, plotIndex);
                }
            }

            DrawGoalSoilHeldLine(crossStep, bag, crossSoilItem!, yieldSoilItem!);
        }

        /// <summary>What the bag holds against what one round takes (<c>crossStep.Beds / 2</c> pairs, since a
        /// round is what one "Plant" press spends), read from the same <see cref="Bags.Scan"/> the handoff used.
        /// Names the items it counted: the step's sentence quotes the route's assumed grade, while BestSoil
        /// resolves whatever grade the player really has. One item named once when both preferences resolved
        /// to the same item.</summary>
        private static void DrawGoalSoilHeldLine(CrossStep crossStep, IReadOnlyList<SlotView> bag, SoilItem crossSoilItem, SoilItem yieldSoilItem)
        {
            var pairs = crossStep.Beds / 2;
            var stock = PlantingStock.FromBag(bag);

            if (crossSoilItem.ItemId == yieldSoilItem.ItemId)
            {
                var heldCount = stock.Count(crossSoilItem.ItemId);
                Hub.Text(Loc.Format(Strings.Goal_SoilHeldSame, Formats.Number(heldCount), ItemSheet.Name(crossSoilItem.ItemId)),
                    heldCount >= pairs * 2 ? Hub.Tone.Good : Hub.Tone.Warn);
                return;
            }

            var crossHeld = stock.Count(crossSoilItem.ItemId);
            var yieldHeld = stock.Count(yieldSoilItem.ItemId);
            Hub.Text(Loc.Format(Strings.Goal_SoilHeld,
                    Formats.Number(crossHeld), ItemSheet.Name(crossSoilItem.ItemId),
                    Formats.Number(yieldHeld), ItemSheet.Name(yieldSoilItem.ItemId)),
                crossHeld >= pairs && yieldHeld >= pairs ? Hub.Tone.Good : Hub.Tone.Warn);
        }

        /// <summary>The whole sentence saying which seed one more planting of the step lacks, or null when both
        /// are covered. A complete sentence rather than a fragment, since "1 more X" and "X and Y" inflect the
        /// host sentence differently in Spanish. One press plants one attempt, so this checks against 1.</summary>
        private static string? MissingSeedForHandoff(CrossStep step, IReadOnlyDictionary<uint, int> held)
        {
            var noFirst = held.GetValueOrDefault(step.FirstSeedRow) < 1;
            var noSecond = held.GetValueOrDefault(step.SecondSeedRow) < 1;
            if (noFirst && noSecond)
                return Loc.Format(Strings.Goal_NeedBothSeeds, SeedItems.SeedItemName(step.FirstSeedRow), SeedItems.SeedItemName(step.SecondSeedRow));
            if (noFirst)
                return Loc.Format(Strings.Goal_NeedOneMoreSeed, SeedItems.SeedItemName(step.FirstSeedRow));
            if (noSecond)
                return Loc.Format(Strings.Goal_NeedOneMoreSeed, SeedItems.SeedItemName(step.SecondSeedRow));
            return null;
        }

        /// <summary>The per-patch handoff: plants exactly the beds named above, on this one patch, and stops. It
        /// never queues a second step, plants a second patch or re-runs itself. <paramref name="isNearestReachable"/>
        /// makes it the window's one gold button; <paramref name="multiplePatches"/> picks the label that reads
        /// right ("this step" only makes sense with one patch); <paramref name="otherBedsWaiting"/> is the
        /// confirm's count of beds still unplanted on every other patch in the split.</summary>
        private static void DrawGoalHandoff(PatchLayout layout, bool isNearestReachable, bool multiplePatches, int otherBedsWaiting, sbyte? plotIndex)
        {
            var patch = layout.Patch;
            var plan = layout.Plan;
            if (plan.Steps.Count == 0 || !CrossPlanner.Verify(plan, patch))
            {
                Hub.Text(Strings.Goal_CannotFitStep, Hub.Tone.Muted);
                return;
            }

            if (GardenerGuard.ReachBlockingReason(patch) is not null)
            {
                var distance = Plugin.ObjectTable.LocalPlayer?.Position is { } pos
                    ? Vector3.Distance(pos, patch.Center)
                    : float.PositiveInfinity;
                Hub.Text(Loc.Format(Strings.Goal_PatchOutOfReach, Formats.Number(distance, "F1")), Hub.Tone.Muted);
                return;
            }

            // Borrows the game's own "Plant Seeds" verb: the label names the same action the bed menu offers,
            // correct in every client language.
            var buttonLabel = multiplePatches
                ? Loc.Format(Strings.Goal_PlantHereButton, GameWords.Action(MenuKey.SetSeed))
                : Loc.Format(Strings.Goal_PlantStepButton, GameWords.Action(MenuKey.SetSeed));
            if (isNearestReachable ? Hub.Primary(buttonLabel) : Hub.Secondary(buttonLabel))
            {
                if (Plugin.C.ConfirmBeforeRun)
                    ImGui.OpenPopup("confirm-plant");
                else
                    StartGoalStep(plan, patch);
            }

            using var popup = ImRaii.Popup("confirm-plant");
            if (!popup)
                return;
            Hub.Section(Strings.Goal_ConfirmPlantStepTitle);
            var body = Loc.Format(Strings.Goal_ConfirmPlantPatchBody, PatchLabel.Header(patch, plotIndex), PlantingPhrase(plan));
            if (otherBedsWaiting > 0)
                ConfirmProse(body, Loc.Format(
                    otherBedsWaiting == 1 ? Strings.Goal_ConfirmOtherPatchesPending_One : Strings.Goal_ConfirmOtherPatchesPending_Other,
                    Formats.Number(otherBedsWaiting)));
            else
                ConfirmProse(body);
            if (ConfirmButtons("confirm-plant-actions"))
                StartGoalStep(plan, patch);
        }

        private static void StartGoalStep(LayoutPlan singleStepPlan, Patch patch)
        {
            SchedulerMain.PendingPlan = singleStepPlan;
            SchedulerMain.EnablePlugin(SweepKind.Plan, patch);
        }

        /// <summary>The confirm's roster of what goes where, grouped by seed and soil so a full patch reads as two
        /// clauses rather than eight: "Mandrake Seeds in beds 1, 3, 5 and 7, using Grade 3 Shroud Topsoil;
        /// Almond Seeds in beds 2, 4, 6 and 8, using Grade 3 Thanalan Topsoil". A fill step plants two soils,
        /// since only the crossing beds take the soil that moves the intercross rate.</summary>
        private static string PlantingPhrase(LayoutPlan plan)
        {
            var clauses = plan.Steps
                .GroupBy(s => (s.SeedRow, s.SoilItemId),
                    (key, steps) => (key.SeedRow, key.SoilItemId, Beds: steps.Select(s => s.BedNumber).OrderBy(n => n).ToList()))
                .OrderBy(g => g.Beds[0])
                .Select(g =>
                {
                    var bedList = TextList.And(g.Beds.Select(b => Formats.Number(b)).ToList());
                    var template = g.Beds.Count == 1 ? Strings.Goal_PlantingClause_One : Strings.Goal_PlantingClause_Other;
                    return Loc.Format(template, SeedItems.SeedItemName(g.SeedRow), bedList, ItemSheet.Name(g.SoilItemId));
                });
            return string.Join("; ", clauses);
        }

        /// <summary>Which family drives a <see cref="SoilPreference"/>'s odds, for <see cref="SoilSources.Where"/>.
        /// <see cref="SoilPreference.Fixed"/> pins one item rather than a family, so it falls back to the one
        /// that moves intercross odds, the same choice <see cref="GoalRoute"/> makes with no live pin to read.</summary>
        private static SoilFamily SoilFamilyForPreference(SoilPreference preference) => preference switch
        {
            SoilPreference.HighestThanalan => SoilFamily.Thanalan,
            SoilPreference.HighestShroud => SoilFamily.Shroud,
            SoilPreference.HighestLaNoscean => SoilFamily.LaNoscean,
            SoilPreference.Fixed => SoilFamily.Thanalan,
            _ => throw new ArgumentOutOfRangeException(nameof(preference), preference, "unhandled SoilPreference"),
        };

        private static string GoalAgePhrase(DateTimeOffset at)
        {
            var span = DateTimeOffset.UtcNow - at;
            return span.TotalHours < 1
                ? Phrases.Minutes(Math.Max(1, (int)span.TotalMinutes))
                : span.TotalHours > 48 ? Phrases.Days(Math.Round(span.TotalDays)) : Phrases.Hours(Math.Round(span.TotalHours));
        }
    }
}
