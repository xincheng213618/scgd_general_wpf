using SqlSugar;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Database;

internal readonly record struct QuerySessionKey(Type EntityType, bool IsReadOnly);

internal sealed record GenericQueryConditionState(string PropertyName, QueryOperator Operator, string? InputText, object? Value);

internal sealed record GenericQuerySessionState(int Count, OrderByType OrderByType, IReadOnlyList<GenericQueryConditionState> Conditions)
{
    internal static GenericQuerySessionState Capture(GenericQueryBase query) =>
        new(query.QueryConfig.Count, query.QueryConfig.OrderByType,
            query.QueryConditions.Where(GenericQueryConditionSupport.HasConditionValue)
                .Select(c => new GenericQueryConditionState(c.Property!.Name, c.Operator, c.InputText?.Trim(), c.Value)).ToArray());

    internal bool Matches(GenericQuerySessionState other) =>
        Count == other.Count && OrderByType == other.OrderByType && Conditions.SequenceEqual(other.Conditions);
}

/// <summary>Successful searches only. Never store a window, SQL, database connection or result objects.</summary>
internal static class GenericQuerySessionStore
{
    private sealed class Session
    {
        internal GenericQuerySessionState? Current { get; set; }
        internal List<GenericQuerySessionState> Recent { get; } = [];
    }

    private const int RecentLimit = 8;
    private static readonly Dictionary<QuerySessionKey, Session> Sessions = [];

    internal static GenericQuerySessionState? Load(QuerySessionKey key)
    {
        lock (Sessions)
            return Sessions.GetValueOrDefault(key)?.Current;
    }

    internal static IReadOnlyList<GenericQuerySessionState> Recent(QuerySessionKey key)
    {
        lock (Sessions)
            return Sessions.GetValueOrDefault(key)?.Recent.ToArray() ?? [];
    }

    internal static bool HasRecent(QuerySessionKey key)
    {
        lock (Sessions)
            return Sessions.ContainsKey(key);
    }

    internal static void Remember(QuerySessionKey key, GenericQuerySessionState state)
    {
        lock (Sessions)
        {
            if (!Sessions.TryGetValue(key, out var session))
                Sessions[key] = session = new Session();
            session.Current = state;
            session.Recent.RemoveAll(state.Matches);
            session.Recent.Insert(0, state);
            if (session.Recent.Count > RecentLimit)
                session.Recent.RemoveAt(RecentLimit);
        }
    }

    internal static void ClearCurrent(QuerySessionKey key)
    {
        lock (Sessions)
            if (Sessions.TryGetValue(key, out var session)) session.Current = null;
    }

    internal static void Clear(QuerySessionKey key)
    {
        lock (Sessions)
            Sessions.Remove(key);
    }
}
