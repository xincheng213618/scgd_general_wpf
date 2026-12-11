using ColorVision.Database;
using ColorVision.Engine.Templates.Flow;
using log4net;
using Microsoft.Data.Sqlite;
using System;
using System.IO;

namespace ColorVision.Engine.FlowProcessing.Editor;

/// <summary>Stores a Windows user's default view and per-workflow choices outside the workflow documents.</summary>
internal sealed class FlowDisplayPreferenceStore(string databasePath)
{
    private const string DefaultViewKey = ""; // A true value for this reserved row selects the complexity rule.
    // Keep view choices from the previous list-by-default rollout separate.
    private const string TableName = "flow_display_preferences";
    private const string EnsureTableSql = $"""
        CREATE TABLE IF NOT EXISTS {TableName} (
            document_key TEXT PRIMARY KEY NOT NULL,
            list_view INTEGER NOT NULL CHECK(list_view IN (0, 1))
        );
        """;
    private static readonly ILog Log = LogManager.GetLogger(typeof(FlowDisplayPreferenceStore));
    private static readonly (bool? ExplicitChoice, bool UseGraphByDefault) DefaultPreference = (null, true);
    private readonly string _databasePath = Path.GetFullPath(databasePath);

    internal static FlowDisplayPreferenceStore Default { get; } = new(LocalTemplateStore.DefaultDatabasePath);
    internal event EventHandler<EventArgs>? PreferencesReset;

    internal static string FileKey(string path) => $"file:{Path.GetFullPath(path).ToUpperInvariant()}";

    internal static string? TemplateKey(FlowParam? flow)
    {
        if (flow == null)
            return null;

        return string.IsNullOrWhiteSpace(flow.FlowKey)
            ? FlowTemplateIdentity.Create(flow.Id, flow.ResourceId, flow.ResourceCode)
            : flow.FlowKey;
    }

    internal (bool? ExplicitChoice, bool UseGraphByDefault) Read(string? documentKey)
    {
        if (!File.Exists(_databasePath))
            return DefaultPreference;

        try
        {
            using var connection = Open(SqliteOpenMode.ReadOnly);
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT 1 FROM sqlite_schema WHERE type='table' AND name='{TableName}'";
            if (command.ExecuteScalar() == null)
                return DefaultPreference;

            command.CommandText = $"SELECT document_key, list_view FROM {TableName} WHERE document_key IN ($document, $default)";
            command.Parameters.AddWithValue("$document", documentKey is null ? DBNull.Value : documentKey);
            command.Parameters.AddWithValue("$default", DefaultViewKey);
            using var reader = command.ExecuteReader();
            var (explicitChoice, useGraphByDefault) = DefaultPreference;
            while (reader.Read())
            {
                if (reader.GetString(0) == DefaultViewKey)
                    useGraphByDefault = !reader.GetBoolean(1);
                else
                    explicitChoice = reader.GetBoolean(1);
            }
            return (explicitChoice, useGraphByDefault);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("Could not read the local workflow view preference.", ex);
            return DefaultPreference;
        }
    }

    internal void Write(string documentKey, bool showList)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentKey);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
            using var connection = Open(SqliteOpenMode.ReadWriteCreate);
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                {EnsureTableSql}
                INSERT INTO {TableName}(document_key, list_view) VALUES($key, $listView)
                ON CONFLICT(document_key) DO UPDATE SET list_view=excluded.list_view;
                """;
            command.Parameters.AddWithValue("$key", documentKey);
            command.Parameters.AddWithValue("$listView", showList ? 1 : 0);
            command.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("Could not save the local workflow view preference.", ex);
        }
    }

    internal bool TryResetAll(bool useGraphByDefault)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
            using var connection = Open(SqliteOpenMode.ReadWriteCreate);
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                {EnsureTableSql}
                DELETE FROM {TableName};
                INSERT INTO {TableName}(document_key, list_view) VALUES($default, $preferListWhenSimple);
                """;
            command.Parameters.AddWithValue("$default", DefaultViewKey);
            command.Parameters.AddWithValue("$preferListWhenSimple", useGraphByDefault ? 0 : 1);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("Could not reset the local workflow view preferences.", ex);
            return false;
        }

        PreferencesReset?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
