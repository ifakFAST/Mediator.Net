// Licensed to ifak e.V. under one or more agreements.
// ifak e.V. licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;

namespace Ifak.Fast.Mediator.Timeseries;

/// <summary>
/// Channel decorator for variables of DataType.Timeseries: values are stored in the
/// compact representation of TimeseriesCompaction and expanded again when read.
/// </summary>
public sealed class TimeseriesCompactChannel(Channel inner) : Channel
{
    public override ChannelRef Ref => inner.Ref;

    public override void Update(VTQ[] data) => inner.Update(TimeseriesCompaction.Encode(data));

    public override void Insert(VTQ[] data) => inner.Insert(TimeseriesCompaction.Encode(data));

    public override void Upsert(VTQ[] data) => inner.Upsert(TimeseriesCompaction.Encode(data));

    public override void ReplaceAll(VTQ[] data) => inner.ReplaceAll(TimeseriesCompaction.Encode(data));

    public override void Append(VTQ[] data, bool ignoreOldDataSets = false) => inner.Append(TimeseriesCompaction.Encode(data), ignoreOldDataSets);

    public override Func<PrepareContext, string?> PrepareAppend(VTQ data, bool allowOutOfOrder) => inner.PrepareAppend(TimeseriesCompaction.Encode(data), allowOutOfOrder);

    public override Timestamp? GetOldestTimestamp() => inner.GetOldestTimestamp();

    public override VTTQ? GetLatest() => TimeseriesCompaction.Decode(inner.GetLatest());

    public override VTTQ? GetLatestTimestampDB(Timestamp startInclusive, Timestamp endInclusive) =>
        TimeseriesCompaction.Decode(inner.GetLatestTimestampDB(startInclusive, endInclusive));

    public override List<VTTQ> ReadData(Timestamp startInclusive, Timestamp endInclusive, int maxValues, BoundingMethod bounding, QualityFilter filter) =>
        TimeseriesCompaction.Decode(inner.ReadData(startInclusive, endInclusive, maxValues, bounding, filter));

    public override List<VTQ> ReadAggregatedIntervals(Timestamp[] intervalBounds, Aggregation aggregation, QualityFilter filter) =>
        TimeseriesCompaction.Decode(inner.ReadAggregatedIntervals(intervalBounds, aggregation, filter));

    public override long DeleteData(Timestamp startInclusive, Timestamp endInclusive) => inner.DeleteData(startInclusive, endInclusive);

    public override long DeleteData(Timestamp[] timestamps) => inner.DeleteData(timestamps);

    public override long DeleteAll() => inner.DeleteAll();

    public override void Truncate() => inner.Truncate();

    public override long CountAll() => inner.CountAll();

    public override long CountData(Timestamp startInclusive, Timestamp endInclusive, QualityFilter filter) => inner.CountData(startInclusive, endInclusive, filter);
}
