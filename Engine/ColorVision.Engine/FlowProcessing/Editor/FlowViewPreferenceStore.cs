using ColorVision.Database;
using ColorVision.Engine.Templates.Flow;
using log4net;
using Microsoft.Data.Sqlite;
using System;
using System.IO;

namespace ColorVision.Engine.FlowProcessing.Editor;

/// <summary>Stores a Windows user's default view and per-workflow choices outside the workflow documents.</summary>
internal sealed class FlowViewPreferenceStore(string databasePath)
{
    private const string DefaultViewKey = ""; // Real keys describe a file or a template.
    private const string EnsureTableSql = """
        CREATE TABLE IF NOT EXISTS flow_view_preferences (
            document_key TEXT PRIMARY KEY NOT NULL,
            list_view INTEGER NOT NULL CHECK(list_view IN (0, 1))
        );
        """;
    private static readonly ILog Log = LogManager.GetLogger(typeof(FlowViewPreferenceStore));
    private readonly string _databasePath = Path.GetFullPath(databasePath);

    internal static FlowViewPreferenceStore Default { get; } = new(LocalTemplateStore.DefaultDatabasePath);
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
            return default;

        try
        {
            using var connection = Open(SqliteOpenMode.ReadOnly);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='flow_view_preferences'";
            if (command.ExecuteScalar() == null)
                return default;

            command.CommandText = "SELECT document_key, list_view FROM flow_view_preferences WHERE document_key IN ($document, $default)";
            command.Parameters.AddWithValue("$document", documentKey is null ? DBNull.Value : documentKey);
            command.Parameters.AddWithValue("$default", DefaultViewKey);
            using var reader = command.ExecuteReader();
            bool? explicitChoice = null;
            bool useGraphByDefault = false;
            while (reader.Read())
            {
                if (reader.GetString(0) == DefaultViewKey)
                    useGraphByDefault = true;
                else
                    explicitChoice = reader.GetBoolean(1);
            }
            return (explicitChoice, useGraphByDefault);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("Could not read the local workflow view preference.", ex);
            return default;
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
                INSERT INTO flow_view_preferences(document_key, list_view) VALUES($key, $listView)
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
                DELETE FROM flow_view_preferences;
                INSERT INTO flow_view_preferences(document_key, list_view)
                SELECT $default, 0 WHERE $useGraph = 1;
                """;
            command.Parameters.AddWithValue("$default", DefaultViewKey);
            command.Parameters.AddWithValue("$useGraph", useGraphByDefault ? 1 : 0);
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
