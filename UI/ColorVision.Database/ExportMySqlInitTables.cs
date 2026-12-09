#pragma warning disable CA1822
using ColorVision.UI;
using ColorVision.Database.Properties;
using log4net;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Database
{
    public interface IInitTables
    {

    }

    public static class MySqlTableInitializer
    {
        private const string TimestampExpression = @"CURRENT_TIMESTAMP(?:\([0-6]?\))?";
        private const RegexOptions SqlRegexOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex SetTimestampDefault = new(
            $@"\A\s*ALTER\s+TABLE\s+(?<table>`[^`]+`)\s+ALTER\s+COLUMN\s+(?<column>`[^`]+`)\s+SET\s+DEFAULT\s+\(\s*{TimestampExpression}\s*\)\s*;?\s*\z",
            SqlRegexOptions);
        private static readonly Regex TemporalColumnType = new(@"\A(?:datetime|timestamp)(?<precision>\([0-6]\))?\z", SqlRegexOptions);
        private static readonly Regex TemporalColumnExtra = new($@"\A(?:ON UPDATE {TimestampExpression})?\z", SqlRegexOptions);
        private static readonly ILog log = LogManager.GetLogger(typeof(MySqlTableInitializer));

        public static async Task InitializeWithNotificationAsync(Window? owner = null)
        {
            try
            {
                await InitializeAsync();
                log.Info("Mysql表初始化完成");
                ShowMessage(owner, Resources.DB_InitSuccess, Resources.DB_Success, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                log.Error("初始化Mysql表失败", ex);
                ShowMessage(owner, Resources.DB_InitFailed, Resources.DB_Error, MessageBoxImage.Error);
            }
        }

        public static Task InitializeAsync() => Task.Run(Initialize);

        private static void Initialize()
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            IEnumerable<Type> tableTypes = AssemblyHandler.GetInstance().GetImplementationTypes(typeof(IInitTables));
            InitTableTypes(tableTypes, type =>
            {
                using var DB = CreateInitializationClient(MySqlControl.GetConnectionString());
                DB.CodeFirst.InitTables(type);
            });

            stopwatch.Stop();
            log.Info($"InitTables：{stopwatch.Elapsed.TotalSeconds} 秒");
        }

        internal static SqlSugarClient CreateInitializationClient(string connectionString)
        {
            var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = connectionString, DbType = SqlSugar.DbType.MySql, IsAutoCloseConnection = true });
            db.Aop.OnExecutingChangeSql = (sql, parameters) => new KeyValuePair<string, SugarParameter[]>(
                RewriteTimestampDefault(sql, (table, column) => ReadLegacyTimestampColumn(db, table, column)), parameters);
            return db;
        }

        internal readonly record struct TimestampColumn(string Type, bool IsNullable, string Extra, string Comment, bool NoBackslashEscapes);

        private static TimestampColumn? ReadLegacyTimestampColumn(SqlSugarClient db, string table, string column)
        {
            var rows = db.Ado.GetDataTable("""
                SELECT COLUMN_TYPE, IS_NULLABLE, EXTRA, COLUMN_COMMENT,
                       FIND_IN_SET('NO_BACKSLASH_ESCAPES', @@SESSION.sql_mode) <> 0
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE() AND COLUMN_NAME = @column
                  AND IF(@@lower_case_table_names = 0, BINARY TABLE_NAME = @table, TABLE_NAME = @table)
                  AND VERSION() LIKE '5.7.%'
                """, new SugarParameter("@table", table), new SugarParameter("@column", column)).Rows;
            if (rows.Count != 1)
                return null;

            var row = rows[0];
            return new((string)row[0], (string)row[1] == "YES", (string)row[2], (string)row[3], Convert.ToBoolean(row[4]));
        }

        internal static string RewriteTimestampDefault(string sql, Func<string, string, TimestampColumn?> readColumn)
        {
            Match statement = SetTimestampDefault.Match(sql);
            if (!statement.Success)
                return sql;

            // MySQL 5.7 only accepts literals in ALTER COLUMN SET DEFAULT. MODIFY requires
            // the full column definition, including its precision, ON UPDATE clause and comment.
            string table = statement.Groups["table"].Value;
            string column = statement.Groups["column"].Value;
            if (readColumn(table[1..^1], column[1..^1]) is not { } definition)
                return sql;

            Match type = TemporalColumnType.Match(definition.Type);
            if (!type.Success || !TemporalColumnExtra.IsMatch(definition.Extra))
                return sql;

            string nullability = definition.IsNullable ? "NULL" : "NOT NULL";
            string onUpdate = definition.Extra.Length == 0 ? string.Empty : $" {definition.Extra}";
            // The connector's DDL parameter expansion can still escape backslashes in this SQL mode.
            string comment = definition.Comment.Replace("'", "''", StringComparison.Ordinal);
            if (!definition.NoBackslashEscapes)
                comment = comment.Replace("\\", "\\\\", StringComparison.Ordinal);

            return $"ALTER TABLE {table} MODIFY COLUMN {column} {definition.Type} {nullability} DEFAULT CURRENT_TIMESTAMP{type.Groups["precision"]}{onUpdate} COMMENT '{comment}'";
        }

        internal static void InitTableTypes(IEnumerable<Type> tableTypes, Action<Type> initializer)
        {
            ArgumentNullException.ThrowIfNull(tableTypes);
            ArgumentNullException.ThrowIfNull(initializer);

            List<Exception> failures = new();
            foreach (Type type in tableTypes)
            {
                try
                {
                    log.Info($"正在初始化表：{type.Name}");
                    initializer(type);
                }
                catch (Exception ex)
                {
                    log.Error($"初始化表 {type.FullName} 失败", ex);
                    failures.Add(new InvalidOperationException($"初始化表 {type.FullName} 失败。", ex));
                }
            }

            if (failures.Count > 0)
            {
                throw new AggregateException("一个或多个 MySQL 表初始化失败。", failures);
            }
        }

        private static void ShowMessage(Window? owner, string message, string caption, MessageBoxImage image)
        {
            if (owner == null)
                MessageBox.Show(message, caption, MessageBoxButton.OK, image);
            else
                MessageBox.Show(owner, message, caption, MessageBoxButton.OK, image);
        }
    }
}
