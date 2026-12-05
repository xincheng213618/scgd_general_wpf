namespace ProjectARVRPro
{
    public enum ResultTimelinePhaseKind
    {
        ExternalPictureSwitch,
        DevicePictureSwitch,
        FlowPreparation,
        PreProcessing,
        FlowExecution,
        ResultProcessing,
        SideTransition,
        Unattributed,
    }

    public sealed class ResultTimelineSegment
    {
        public ResultTimelinePhaseKind Kind { get; init; }
        public double StartUnits { get; init; }
        public double WidthUnits { get; init; }
        public double DurationMilliseconds { get; init; }
        public string ToolTip { get; init; } = string.Empty;
    }

    public sealed class ResultTimelineFlowRow
    {
        public int FlowSequence { get; init; }
        public string FlowName { get; init; } = string.Empty;
        public string Label => $"{FlowSequence:00}  {FlowName}";
        public string ExecutionTimeText { get; init; } = string.Empty;
        public IReadOnlyList<ResultTimelineSegment> Segments { get; init; } = [];
    }

    public sealed class ResultTimelinePresentation
    {
        public string TitleText { get; init; } = "整组时间轴";
        public IReadOnlyList<ResultTimelineFlowRow> Rows { get; init; } = [];
        public string SummaryText { get; init; } = string.Empty;
        public string NoteText { get; init; } = string.Empty;
        public string StartTimeText { get; init; } = string.Empty;
        public string MiddleTimeText { get; init; } = string.Empty;
        public string EndTimeText { get; init; } = string.Empty;
        public bool HasMeasuredPhases { get; init; }
    }

    public static class ResultTimelineBuilder
    {
        private const double TimelineUnits = 1000;
        private const int MaxFlowPhases = 6;

        public static ResultTimelinePresentation Build(
            ResultStatisticsRecordRow record,
            IEnumerable<ProjectARVRReuslt> flowDetails)
        {
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(flowDetails);

            DateTime startTime = record.StartTime;
            DateTime endTime = record.EndTime >= startTime ? record.EndTime : startTime;
            double totalMilliseconds = (endTime - startTime).TotalMilliseconds;
            if (totalMilliseconds <= 0)
            {
                return new ResultTimelinePresentation
                {
                    SummaryText = "CT 0.000 s",
                    NoteText = "当前记录没有可绘制的时间范围。",
                    StartTimeText = startTime.ToString("HH:mm:ss.fff"),
                    MiddleTimeText = startTime.ToString("HH:mm:ss.fff"),
                    EndTimeText = endTime.ToString("HH:mm:ss.fff"),
                };
            }

            List<ProjectARVRReuslt> details = flowDetails.OrderBy(item => item.Id).ThenBy(item => item.CreateTime).ToList();
            Span<MeasuredPhase> phaseBuffer = stackalloc MeasuredPhase[MaxFlowPhases];
            bool hasRecordedPhasePairs = false;
            foreach (ProjectARVRReuslt detail in details)
            {
                if (ReadMeasuredPhases(detail, phaseBuffer) == 0)
                    continue;

                hasRecordedPhasePairs = true;
                break;
            }
            bool hasMeasuredPhases = false;
            List<ResultTimelineFlowRow> rows = hasRecordedPhasePairs
                ? BuildMeasuredRows(startTime, endTime, details, phaseBuffer, out hasMeasuredPhases)
                : BuildLegacyRows(startTime, endTime, details);

            double flowMilliseconds = 0;
            double switchMilliseconds = 0;
            double knownNonFlowMilliseconds = 0;
            double unattributedMilliseconds = 0;
            foreach (ResultTimelineFlowRow row in rows)
            {
                foreach (ResultTimelineSegment segment in row.Segments)
                {
                    switch (segment.Kind)
                    {
                        case ResultTimelinePhaseKind.FlowExecution:
                            flowMilliseconds += segment.DurationMilliseconds;
                            break;
                        case ResultTimelinePhaseKind.ExternalPictureSwitch:
                        case ResultTimelinePhaseKind.DevicePictureSwitch:
                            switchMilliseconds += segment.DurationMilliseconds;
                            break;
                        case ResultTimelinePhaseKind.FlowPreparation:
                        case ResultTimelinePhaseKind.PreProcessing:
                        case ResultTimelinePhaseKind.ResultProcessing:
                            knownNonFlowMilliseconds += segment.DurationMilliseconds;
                            break;
                        case ResultTimelinePhaseKind.Unattributed:
                            unattributedMilliseconds += segment.DurationMilliseconds;
                            break;
                    }
                }
            }
            bool hasCompletePgCycles = TrySumPgCycles(details, startTime, endTime, out double pgCycleMilliseconds);
            string summary = hasMeasuredPhases && hasCompletePgCycles
                ? $"CT {Format(totalMilliseconds)} · PG→执行结束 {Format(pgCycleMilliseconds)}（含执行 {Format(flowMilliseconds)}） · 执行后/空档 {Format(Math.Max(0, totalMilliseconds - pgCycleMilliseconds))}"
                : hasRecordedPhasePairs
                    ? $"CT {Format(totalMilliseconds)} · 已归因流程 {Format(flowMilliseconds)} · PG应答/切图 {Format(switchMilliseconds)} · 其余处理/空档 {Format(knownNonFlowMilliseconds + unattributedMilliseconds)}"
                    : $"CT {Format(totalMilliseconds)} · 流程 {Format(flowMilliseconds)} · 非流程间隔 {Format(Math.Max(0, totalMilliseconds - flowMilliseconds))}";

            return new ResultTimelinePresentation
            {
                Rows = rows,
                SummaryText = summary,
                NoteText = hasRecordedPhasePairs
                    ? "时间轴显示批次内的应答/切图、准备、执行和结果处理；灰色为无法归因的间隔。PG 周期汇总须有完整且互不重叠的边界。"
                    : "旧记录仅能由流程结束时间和耗时推算绿色执行段；灰色包含切图、预处理、结果处理及等待，不能再细分。",
                StartTimeText = startTime.ToString("HH:mm:ss.fff"),
                MiddleTimeText = startTime.AddMilliseconds(totalMilliseconds / 2).ToString("HH:mm:ss.fff"),
                EndTimeText = endTime.ToString("HH:mm:ss.fff"),
                HasMeasuredPhases = hasMeasuredPhases,
            };
        }

        public static ResultTimelinePresentation BuildCombined(
            ResultStatisticsCombinedRecordRow record,
            IEnumerable<ProjectARVRReuslt> leftFlowDetails,
            IEnumerable<ProjectARVRReuslt> rightFlowDetails)
        {
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(leftFlowDetails);
            ArgumentNullException.ThrowIfNull(rightFlowDetails);

            double totalMilliseconds = record.CycleTimeMilliseconds;
            if (totalMilliseconds <= 0)
            {
                return new ResultTimelinePresentation
                {
                    TitleText = "L/R 全批次时间轴",
                    SummaryText = "全批次 CT 0.000 s",
                    NoteText = "当前 L/R 记录没有可绘制的时间范围。",
                    StartTimeText = record.StartTime.ToString("HH:mm:ss.fff"),
                    MiddleTimeText = record.RightStartTime.ToString("HH:mm:ss.fff"),
                    EndTimeText = record.EndTime.ToString("HH:mm:ss.fff"),
                };
            }

            ResultTimelinePresentation left = Build(record.Left, leftFlowDetails);
            ResultTimelinePresentation right = Build(record.Right, rightFlowDetails);
            var rows = new List<ResultTimelineFlowRow>();
            rows.AddRange(MapSideRows("L", left.Rows, record.Left, record.StartTime, record.EndTime, 0));
            if (record.RightStartTime > record.LeftEndTime)
            {
                rows.Add(new ResultTimelineFlowRow
                {
                    FlowSequence = rows.Count + 1,
                    FlowName = "L 完成 → R Init",
                    ExecutionTimeText = record.TransitionText,
                    Segments =
                    [
                        CreateSegment(
                            ResultTimelinePhaseKind.SideTransition,
                            record.LeftEndTime,
                            record.RightStartTime,
                            record.StartTime,
                            record.EndTime),
                    ],
                });
            }
            rows.AddRange(MapSideRows("R", right.Rows, record.Right, record.StartTime, record.EndTime, rows.Count));

            return new ResultTimelinePresentation
            {
                TitleText = "L/R 全批次时间轴",
                Rows = rows,
                SummaryText = $"全批次 CT {Format(record.CycleTimeMilliseconds)} · L {record.Left.CycleTimeText} · L→R 等待 {record.TransitionText} · R {record.Right.CycleTimeText}",
                NoteText = $"里程碑：L Init {record.StartTime:HH:mm:ss.fff} · L 完成 {record.LeftEndTime:HH:mm:ss.fff} · R Init {record.RightStartTime:HH:mm:ss.fff} · R 完成 {record.EndTime:HH:mm:ss.fff}。灰色仍表示单侧批次内无法细分的时间。",
                StartTimeText = $"L Init {record.StartTime:HH:mm:ss.fff}",
                MiddleTimeText = $"L完 {record.LeftEndTime:HH:mm:ss.fff} / R Init {record.RightStartTime:HH:mm:ss.fff}",
                EndTimeText = $"R完 {record.EndTime:HH:mm:ss.fff}",
                HasMeasuredPhases = left.HasMeasuredPhases || right.HasMeasuredPhases,
            };
        }

        private static IEnumerable<ResultTimelineFlowRow> MapSideRows(
            string side,
            IEnumerable<ResultTimelineFlowRow> source,
            ResultStatisticsRecordRow sideRecord,
            DateTime combinedStart,
            DateTime combinedEnd,
            int sequenceOffset)
        {
            double combinedMilliseconds = Math.Max(1, (combinedEnd - combinedStart).TotalMilliseconds);
            double sideMilliseconds = Math.Max(0, (sideRecord.EndTime - sideRecord.StartTime).TotalMilliseconds);
            double sideOffsetMilliseconds = Math.Max(0, (sideRecord.StartTime - combinedStart).TotalMilliseconds);
            int index = 0;
            foreach (ResultTimelineFlowRow row in source)
            {
                index++;
                yield return new ResultTimelineFlowRow
                {
                    FlowSequence = sequenceOffset + index,
                    FlowName = $"{side} · {row.FlowName}",
                    ExecutionTimeText = row.ExecutionTimeText,
                    Segments = row.Segments.Select(segment => new ResultTimelineSegment
                    {
                        Kind = segment.Kind,
                        StartUnits = Math.Clamp(
                            (sideOffsetMilliseconds + segment.StartUnits / TimelineUnits * sideMilliseconds)
                                / combinedMilliseconds * TimelineUnits,
                            0,
                            TimelineUnits),
                        WidthUnits = Math.Max(
                            1.5,
                            segment.WidthUnits / TimelineUnits * sideMilliseconds / combinedMilliseconds * TimelineUnits),
                        DurationMilliseconds = segment.DurationMilliseconds,
                        ToolTip = $"{side} · {segment.ToolTip}",
                    }).ToList(),
                };
            }
        }

        private static List<ResultTimelineFlowRow> BuildMeasuredRows(
            DateTime batchStart,
            DateTime batchEnd,
            List<ProjectARVRReuslt> flowDetails,
            Span<MeasuredPhase> phaseBuffer,
            out bool hasMeasuredPhases)
        {
            hasMeasuredPhases = false;
            var rows = new List<ResultTimelineFlowRow>();
            DateTime cursor = batchStart;
            for (int index = 0; index < flowDetails.Count; index++)
            {
                ProjectARVRReuslt detail = flowDetails[index];
                int sequence = index + 1;
                string flowName = string.IsNullOrWhiteSpace(detail.Model) ? $"流程 {sequence}" : detail.Model;
                int phaseCount = ReadMeasuredPhases(detail, phaseBuffer);
                bool hasRecordedPhases = phaseCount > 0;
                if (!hasRecordedPhases)
                {
                    DateTime inferredEnd = Clamp(detail.CreateTime, batchStart, batchEnd);
                    DateTime inferredStart = Clamp(inferredEnd.AddMilliseconds(-Math.Max(0, detail.RunTime)), batchStart, batchEnd);
                    if (inferredEnd > inferredStart)
                        phaseBuffer[phaseCount++] = new(ResultTimelinePhaseKind.FlowExecution, inferredStart, inferredEnd);
                }

                Span<MeasuredPhase> flowPhases = phaseBuffer[..phaseCount];
                flowPhases.Sort(static (left, right) =>
                {
                    int order = left.Start.CompareTo(right.Start);
                    return order != 0 ? order : ((int)left.Kind).CompareTo((int)right.Kind);
                });

                var segments = new List<ResultTimelineSegment>();
                DateTime flowCursor = cursor;
                double executionMilliseconds = 0;
                foreach ((ResultTimelinePhaseKind kind, DateTime phaseStart, DateTime phaseEnd) in flowPhases)
                {
                    if (phaseStart < batchStart || phaseEnd > batchEnd)
                        continue;

                    hasMeasuredPhases |= hasRecordedPhases;
                    if (phaseStart > flowCursor)
                        segments.Add(CreateSegment(ResultTimelinePhaseKind.Unattributed, flowCursor, phaseStart, batchStart, batchEnd));
                    ResultTimelineSegment segment = CreateSegment(kind, phaseStart, phaseEnd, batchStart, batchEnd);
                    segments.Add(segment);
                    if (kind == ResultTimelinePhaseKind.FlowExecution)
                        executionMilliseconds += segment.DurationMilliseconds;
                    if (phaseEnd > flowCursor)
                        flowCursor = phaseEnd;
                }

                cursor = flowCursor > cursor ? flowCursor : cursor;
                rows.Add(new ResultTimelineFlowRow
                {
                    FlowSequence = sequence,
                    FlowName = flowName,
                    ExecutionTimeText = executionMilliseconds > 0 ? Format(executionMilliseconds) : "-",
                    Segments = segments,
                });
            }

            if (cursor < batchEnd)
            {
                ResultTimelineSegment trailing = CreateSegment(ResultTimelinePhaseKind.Unattributed, cursor, batchEnd, batchStart, batchEnd);
                if (rows.Count == 0)
                {
                    rows.Add(new ResultTimelineFlowRow
                    {
                        FlowSequence = 1,
                        FlowName = "未记录流程",
                        ExecutionTimeText = "-",
                        Segments = [trailing],
                    });
                }
                else
                {
                    ResultTimelineFlowRow last = rows[^1];
                    rows[^1] = new ResultTimelineFlowRow
                    {
                        FlowSequence = last.FlowSequence,
                        FlowName = last.FlowName,
                        ExecutionTimeText = last.ExecutionTimeText,
                        Segments = last.Segments.Concat([trailing]).ToList(),
                    };
                }
            }

            return rows;
        }

        private readonly record struct MeasuredPhase(ResultTimelinePhaseKind Kind, DateTime Start, DateTime End);

        private static int ReadMeasuredPhases(ProjectARVRReuslt detail, Span<MeasuredPhase> buffer)
        {
            int count = 0;
            AddMeasuredPhase(buffer, ref count, ResultTimelinePhaseKind.ExternalPictureSwitch, detail.SwitchRequestedAt, detail.SwitchAcknowledgedAt);
            AddMeasuredPhase(buffer, ref count, ResultTimelinePhaseKind.FlowPreparation, detail.SwitchAcknowledgedAt, detail.PictureSwitchStartedAt);
            AddMeasuredPhase(buffer, ref count, ResultTimelinePhaseKind.DevicePictureSwitch, detail.PictureSwitchStartedAt, detail.PictureSwitchCompletedAt);
            AddMeasuredPhase(buffer, ref count, ResultTimelinePhaseKind.PreProcessing, detail.PictureSwitchCompletedAt, detail.PreProcessingCompletedAt);
            AddMeasuredPhase(buffer, ref count, ResultTimelinePhaseKind.FlowExecution, detail.FlowStartedAt, detail.FlowCompletedAt);
            AddMeasuredPhase(buffer, ref count, ResultTimelinePhaseKind.ResultProcessing, detail.FlowCompletedAt, detail.ResultProcessingCompletedAt);
            return count;
        }

        private static void AddMeasuredPhase(Span<MeasuredPhase> buffer, ref int count, ResultTimelinePhaseKind kind, DateTime? start, DateTime? end)
        {
            if (TryCreatePhase(start, end, out DateTime phaseStart, out DateTime phaseEnd))
                buffer[count++] = new(kind, phaseStart, phaseEnd);
        }

        private static bool TryCreatePhase(DateTime? start, DateTime? end, out DateTime phaseStart, out DateTime phaseEnd)
        {
            phaseStart = start ?? default;
            phaseEnd = end ?? default;
            return start.HasValue && end.HasValue && phaseEnd > phaseStart;
        }

        private static bool TrySumPgCycles(
            IReadOnlyList<ProjectARVRReuslt> details,
            DateTime batchStart,
            DateTime batchEnd,
            out double durationMilliseconds)
        {
            durationMilliseconds = 0;
            DateTime previousEnd = batchStart;
            foreach (ProjectARVRReuslt detail in details)
            {
                if (!TryCreatePhase(detail.SwitchRequestedAt, detail.FlowCompletedAt, out DateTime start, out DateTime end)
                    || start < previousEnd || end > batchEnd)
                    return false;

                durationMilliseconds += (end - start).TotalMilliseconds;
                previousEnd = end;
            }
            return details.Count > 0;
        }

        private static List<ResultTimelineFlowRow> BuildLegacyRows(
            DateTime batchStart,
            DateTime batchEnd,
            IReadOnlyList<ProjectARVRReuslt> orderedDetails)
        {
            var rows = new List<ResultTimelineFlowRow>();
            DateTime cursor = batchStart;
            int sequence = 0;
            foreach (ProjectARVRReuslt detail in orderedDetails)
            {
                sequence++;
                DateTime flowEnd = Clamp(detail.CreateTime, batchStart, batchEnd);
                DateTime flowStart = Clamp(flowEnd.AddMilliseconds(-Math.Max(0, detail.RunTime)), batchStart, batchEnd);
                var segments = new List<ResultTimelineSegment>();
                if (flowStart > cursor)
                    segments.Add(CreateSegment(ResultTimelinePhaseKind.Unattributed, cursor, flowStart, batchStart, batchEnd));
                if (flowEnd > flowStart)
                    segments.Add(CreateSegment(ResultTimelinePhaseKind.FlowExecution, flowStart, flowEnd, batchStart, batchEnd));
                if (flowEnd > cursor)
                    cursor = flowEnd;

                rows.Add(new ResultTimelineFlowRow
                {
                    FlowSequence = sequence,
                    FlowName = string.IsNullOrWhiteSpace(detail.Model) ? $"流程 {sequence}" : detail.Model,
                    ExecutionTimeText = Format(Math.Max(0, detail.RunTime)),
                    Segments = segments,
                });
            }

            ResultTimelineSegment? trailing = cursor < batchEnd
                ? CreateSegment(ResultTimelinePhaseKind.Unattributed, cursor, batchEnd, batchStart, batchEnd)
                : null;
            if (rows.Count == 0)
            {
                rows.Add(new ResultTimelineFlowRow
                {
                    FlowSequence = 1,
                    FlowName = "未记录流程",
                    ExecutionTimeText = "-",
                    Segments = trailing == null ? [] : [trailing],
                });
            }
            else if (trailing != null)
            {
                ResultTimelineFlowRow last = rows[^1];
                rows[^1] = new ResultTimelineFlowRow
                {
                    FlowSequence = last.FlowSequence,
                    FlowName = last.FlowName,
                    ExecutionTimeText = last.ExecutionTimeText,
                    Segments = last.Segments.Concat([trailing]).ToList(),
                };
            }

            return rows;
        }

        private static ResultTimelineSegment CreateSegment(
            ResultTimelinePhaseKind kind,
            DateTime startTime,
            DateTime endTime,
            DateTime batchStart,
            DateTime batchEnd)
        {
            double totalMilliseconds = (batchEnd - batchStart).TotalMilliseconds;
            double durationMilliseconds = Math.Max(0, (endTime - startTime).TotalMilliseconds);
            double startUnits = Math.Clamp((startTime - batchStart).TotalMilliseconds / totalMilliseconds * TimelineUnits, 0, TimelineUnits);
            double widthUnits = Math.Min(TimelineUnits - startUnits, Math.Max(1.5, durationMilliseconds / totalMilliseconds * TimelineUnits));
            return new ResultTimelineSegment
            {
                Kind = kind,
                StartUnits = startUnits,
                WidthUnits = widthUnits,
                DurationMilliseconds = durationMilliseconds,
                ToolTip = $"{GetPhaseName(kind)} · {startTime:HH:mm:ss.fff} - {endTime:HH:mm:ss.fff} · {Format(durationMilliseconds)}",
            };
        }

        private static DateTime Clamp(DateTime value, DateTime minimum, DateTime maximum)
        {
            if (value < minimum)
                return minimum;
            return value > maximum ? maximum : value;
        }

        private static string GetPhaseName(ResultTimelinePhaseKind kind)
        {
            return kind switch
            {
                ResultTimelinePhaseKind.ExternalPictureSwitch => "PG发送→应答",
                ResultTimelinePhaseKind.DevicePictureSwitch => "设备切图",
                ResultTimelinePhaseKind.FlowPreparation => "流程准备",
                ResultTimelinePhaseKind.PreProcessing => "预处理",
                ResultTimelinePhaseKind.FlowExecution => "流程执行",
                ResultTimelinePhaseKind.ResultProcessing => "执行后处理/保存",
                ResultTimelinePhaseKind.SideTransition => "L→R 等待",
                _ => "未归因间隔",
            };
        }

        private static string Format(double milliseconds) => $"{Math.Max(0, milliseconds) / 1000d:F3} s";
    }
}
