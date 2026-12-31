using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Todoly.Models;

namespace Todoly.Services;

internal static class SqliteStateRepository
{
    private const int SchemaVersion = 4;

    public static AppState Load(string databasePath)
    {
        using var connection = Open(databasePath);
        EnsureSchema(connection);
        return ReadState(connection);
    }

    public static void Save(string databasePath, AppState state)
    {
        using var connection = Open(databasePath);
        EnsureSchema(connection);
        using var transaction = connection.BeginTransaction();
        SaveState(connection, transaction, state);
        transaction.Commit();
    }

    private static SqliteConnection Open(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(versionCommand.ExecuteScalar());
            if (version > SchemaVersion)
                throw new InvalidDataException($"Database schema version {version} is newer than this app supports ({SchemaVersion}).");
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS AppSettings (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS ListGroups (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                SortOrder INTEGER NOT NULL DEFAULT 0,
                IsCollapsed INTEGER NOT NULL,
                CreatedAtTicks INTEGER NOT NULL,
                UpdatedAtUtcTicks INTEGER NOT NULL,
                ContentHash TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Lists (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                GroupId TEXT NOT NULL DEFAULT '',
                SortOrder INTEGER NOT NULL DEFAULT 0,
                ColorKey TEXT NOT NULL,
                IconKey TEXT NOT NULL,
                BackgroundImagePath TEXT NOT NULL,
                CreatedAtTicks INTEGER NOT NULL,
                UpdatedAtUtcTicks INTEGER NOT NULL,
                ContentHash TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Tasks (
                Id TEXT NOT NULL PRIMARY KEY,
                ListId TEXT NOT NULL REFERENCES Lists(Id) ON DELETE CASCADE,
                Title TEXT NOT NULL,
                Notes TEXT NOT NULL,
                IsCompleted INTEGER NOT NULL,
                IsImportant INTEGER NOT NULL,
                IsMyDay INTEGER NOT NULL,
                DueDateTicks INTEGER NULL,
                ReminderTicks INTEGER NULL,
                CompletedAtTicks INTEGER NULL,
                CreatedAtTicks INTEGER NOT NULL,
                RepeatKey TEXT NOT NULL,
                GroupName TEXT NOT NULL DEFAULT '',
                Priority INTEGER NOT NULL DEFAULT 0,
                UpdatedAtUtcTicks INTEGER NOT NULL,
                ContentHash TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Tasks_ListId ON Tasks(ListId);
            CREATE TABLE IF NOT EXISTS Steps (
                Id TEXT NOT NULL PRIMARY KEY,
                TaskId TEXT NOT NULL REFERENCES Tasks(Id) ON DELETE CASCADE,
                Title TEXT NOT NULL,
                IsCompleted INTEGER NOT NULL,
                Position INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Steps_TaskId ON Steps(TaskId);
            CREATE TABLE IF NOT EXISTS Attachments (
                Id TEXT NOT NULL PRIMARY KEY,
                TaskId TEXT NOT NULL REFERENCES Tasks(Id) ON DELETE CASCADE,
                FileName TEXT NOT NULL,
                SizeText TEXT NOT NULL,
                Position INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Attachments_TaskId ON Attachments(TaskId);
            CREATE TABLE IF NOT EXISTS SmartListAppearances (
                Key TEXT NOT NULL PRIMARY KEY,
                ColorKey TEXT NOT NULL,
                BackgroundImagePath TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS SyncOutbox (
                ChangeId TEXT NOT NULL PRIMARY KEY,
                EntityType TEXT NOT NULL,
                EntityId TEXT NOT NULL,
                Operation TEXT NOT NULL,
                ChangedAtUtcTicks INTEGER NOT NULL,
                PayloadVersion INTEGER NOT NULL,
                SyncedAtUtcTicks INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS IX_SyncOutbox_Pending ON SyncOutbox(SyncedAtUtcTicks, ChangedAtUtcTicks);
            CREATE TABLE IF NOT EXISTS SyncMetadata (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            PRAGMA user_version = 4;
            """;
        command.ExecuteNonQuery();

        EnsureTaskColumn(connection, "GroupName", "TEXT NOT NULL DEFAULT ''");
        EnsureTaskColumn(connection, "Priority", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "Lists", "GroupId", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "Lists", "SortOrder", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "ListGroups", "SortOrder", "INTEGER NOT NULL DEFAULT 0");

        using var metadata = connection.CreateCommand();
        metadata.CommandText = "INSERT OR IGNORE INTO SyncMetadata(Key, Value) VALUES ('device_id', $id);";
        metadata.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        metadata.ExecuteNonQuery();
    }

    private static void EnsureTaskColumn(SqliteConnection connection, string name, string definition) =>
        EnsureColumn(connection, "Tasks", name, definition);

    private static void EnsureColumn(SqliteConnection connection, string table, string name, string definition)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase))
                return;
        }

        reader.Dispose();
        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {name} {definition};";
        alter.ExecuteNonQuery();
    }

    private static AppState ReadState(SqliteConnection connection)
    {
        var state = new AppState();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Key, Value FROM AppSettings;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                ReadSetting(state, reader.GetString(0), reader.GetString(1));
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, Name, SortOrder, IsCollapsed, CreatedAtTicks, UpdatedAtUtcTicks FROM ListGroups ORDER BY SortOrder, CreatedAtTicks, rowid;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                state.ListGroups.Add(new TodoListGroup
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    SortOrder = reader.GetInt32(2),
                    IsCollapsed = reader.GetBoolean(3),
                    CreatedAt = LocalDate(reader.GetInt64(4)),
                    UpdatedAtUtc = UtcDate(reader.GetInt64(5))
                });
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, Name, GroupId, SortOrder, ColorKey, IconKey, BackgroundImagePath, CreatedAtTicks, UpdatedAtUtcTicks FROM Lists ORDER BY SortOrder, CreatedAtTicks, rowid;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                state.Lists.Add(new TodoList
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    GroupId = reader.GetString(2),
                    SortOrder = reader.GetInt32(3),
                    ColorKey = reader.GetString(4),
                    IconKey = reader.GetString(5),
                    BackgroundImagePath = reader.GetString(6),
                    CreatedAt = LocalDate(reader.GetInt64(7)),
                    UpdatedAtUtc = UtcDate(reader.GetInt64(8))
                });
        }

        var tasksById = new Dictionary<string, TodoTask>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, ListId, Title, Notes, IsCompleted, IsImportant, IsMyDay, DueDateTicks, ReminderTicks, CompletedAtTicks, CreatedAtTicks, RepeatKey, UpdatedAtUtcTicks, GroupName, Priority FROM Tasks ORDER BY CreatedAtTicks, rowid;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var task = new TodoTask
                {
                    Id = reader.GetString(0),
                    ListId = reader.GetString(1),
                    Title = reader.GetString(2),
                    Notes = reader.GetString(3),
                    IsCompleted = reader.GetBoolean(4),
                    IsImportant = reader.GetBoolean(5),
                    IsMyDay = reader.GetBoolean(6),
                    DueDate = NullableLocalDate(reader, 7),
                    Reminder = NullableLocalDate(reader, 8),
                    CompletedAt = NullableLocalDate(reader, 9),
                    CreatedAt = LocalDate(reader.GetInt64(10)),
                    RepeatKey = reader.GetString(11),
                    UpdatedAtUtc = UtcDate(reader.GetInt64(12)),
                    GroupName = reader.GetString(13),
                    Priority = (TaskPriority)reader.GetInt32(14)
                };
                state.Tasks.Add(task);
                tasksById.Add(task.Id, task);
            }
        }

        ReadChildren(connection, tasksById);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Key, ColorKey, BackgroundImagePath FROM SmartListAppearances;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                state.SmartListAppearances[reader.GetString(0)] = new SmartListAppearance
                {
                    ColorKey = reader.GetString(1),
                    BackgroundImagePath = reader.GetString(2)
                };
        }

        return state;
    }

    private static void ReadChildren(SqliteConnection connection, Dictionary<string, TodoTask> tasksById)
    {
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, TaskId, Title, IsCompleted FROM Steps ORDER BY TaskId, Position;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (tasksById.TryGetValue(reader.GetString(1), out var task))
                    task.Steps.Add(new TodoStep { Id = reader.GetString(0), Title = reader.GetString(2), IsCompleted = reader.GetBoolean(3) });
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, TaskId, FileName, SizeText FROM Attachments ORDER BY TaskId, Position;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (tasksById.TryGetValue(reader.GetString(1), out var task))
                    task.Attachments.Add(new TaskAttachment { Id = reader.GetString(0), FileName = reader.GetString(2), SizeText = reader.GetString(3) });
        }
    }

    private static void SaveState(SqliteConnection connection, SqliteTransaction transaction, AppState state)
    {
        TrackDeletedEntities(connection, transaction, "Tasks", "Task", state.Tasks.Select(task => task.Id));
        TrackDeletedEntities(connection, transaction, "Lists", "List", state.Lists.Select(list => list.Id));
        TrackDeletedEntities(connection, transaction, "ListGroups", "ListGroup", state.ListGroups.Select(group => group.Id));

        foreach (var group in state.ListGroups)
            SaveListGroup(connection, transaction, group);
        foreach (var list in state.Lists)
            SaveList(connection, transaction, list);
        foreach (var task in state.Tasks)
            SaveTask(connection, transaction, task);

        using (var command = CreateCommand(connection, transaction, "DELETE FROM AppSettings;"))
            command.ExecuteNonQuery();
        foreach (var (key, value) in Settings(state))
        {
            using var command = CreateCommand(connection, transaction, "INSERT INTO AppSettings(Key, Value) VALUES ($key, $value);");
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            command.ExecuteNonQuery();
        }

        using (var command = CreateCommand(connection, transaction, "DELETE FROM SmartListAppearances;"))
            command.ExecuteNonQuery();
        foreach (var (key, appearance) in state.SmartListAppearances)
        {
            using var command = CreateCommand(connection, transaction, "INSERT INTO SmartListAppearances(Key, ColorKey, BackgroundImagePath) VALUES ($key, $color, $path);");
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$color", appearance.ColorKey);
            command.Parameters.AddWithValue("$path", appearance.BackgroundImagePath);
            command.ExecuteNonQuery();
        }
    }

    private static void SaveListGroup(SqliteConnection connection, SqliteTransaction transaction, TodoListGroup group)
    {
        var hash = Hash(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("Id", group.Id);
            writer.WriteString("Name", group.Name);
            writer.WriteNumber("SortOrder", group.SortOrder);
            writer.WriteBoolean("IsCollapsed", group.IsCollapsed);
            writer.WriteNumber("CreatedAt", group.CreatedAt.Ticks);
            writer.WriteEndObject();
        });
        group.UpdatedAtUtc = TrackChange(connection, transaction, "ListGroups", "ListGroup", group.Id, hash);
        using var command = CreateCommand(connection, transaction, """
            INSERT INTO ListGroups(Id, Name, SortOrder, IsCollapsed, CreatedAtTicks, UpdatedAtUtcTicks, ContentHash)
            VALUES ($id, $name, $sortOrder, $collapsed, $created, $updated, $hash)
            ON CONFLICT(Id) DO UPDATE SET Name=$name, SortOrder=$sortOrder, IsCollapsed=$collapsed, CreatedAtTicks=$created,
                UpdatedAtUtcTicks=$updated, ContentHash=$hash;
            """);
        command.Parameters.AddWithValue("$id", group.Id);
        command.Parameters.AddWithValue("$name", group.Name);
        command.Parameters.AddWithValue("$sortOrder", group.SortOrder);
        command.Parameters.AddWithValue("$collapsed", group.IsCollapsed);
        command.Parameters.AddWithValue("$created", UtcTicks(group.CreatedAt));
        command.Parameters.AddWithValue("$updated", UtcTicks(group.UpdatedAtUtc));
        command.Parameters.AddWithValue("$hash", hash);
        command.ExecuteNonQuery();
    }

    private static void SaveList(SqliteConnection connection, SqliteTransaction transaction, TodoList list)
    {
        var hash = Hash(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("Id", list.Id);
            writer.WriteString("Name", list.Name);
            writer.WriteString("GroupId", list.GroupId);
            writer.WriteNumber("SortOrder", list.SortOrder);
            writer.WriteString("ColorKey", list.ColorKey);
            writer.WriteString("IconKey", list.IconKey);
            writer.WriteString("BackgroundImagePath", list.BackgroundImagePath);
            writer.WriteNumber("CreatedAt", list.CreatedAt.Ticks);
            writer.WriteEndObject();
        });
        list.UpdatedAtUtc = TrackChange(connection, transaction, "Lists", "List", list.Id, hash);
        using var command = CreateCommand(connection, transaction, """
            INSERT INTO Lists(Id, Name, GroupId, SortOrder, ColorKey, IconKey, BackgroundImagePath, CreatedAtTicks, UpdatedAtUtcTicks, ContentHash)
            VALUES ($id, $name, $groupId, $sortOrder, $color, $icon, $background, $created, $updated, $hash)
            ON CONFLICT(Id) DO UPDATE SET Name=$name, GroupId=$groupId, SortOrder=$sortOrder, ColorKey=$color, IconKey=$icon,
                BackgroundImagePath=$background, CreatedAtTicks=$created, UpdatedAtUtcTicks=$updated, ContentHash=$hash;
            """);
        command.Parameters.AddWithValue("$id", list.Id);
        command.Parameters.AddWithValue("$name", list.Name);
        command.Parameters.AddWithValue("$groupId", list.GroupId);
        command.Parameters.AddWithValue("$sortOrder", list.SortOrder);
        command.Parameters.AddWithValue("$color", list.ColorKey);
        command.Parameters.AddWithValue("$icon", list.IconKey);
        command.Parameters.AddWithValue("$background", list.BackgroundImagePath);
        command.Parameters.AddWithValue("$created", UtcTicks(list.CreatedAt));
        command.Parameters.AddWithValue("$updated", UtcTicks(list.UpdatedAtUtc));
        command.Parameters.AddWithValue("$hash", hash);
        command.ExecuteNonQuery();
    }

    private static void SaveTask(SqliteConnection connection, SqliteTransaction transaction, TodoTask task)
    {
        var hash = Hash(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("Id", task.Id);
            writer.WriteString("ListId", task.ListId);
            writer.WriteString("Title", task.Title);
            writer.WriteString("Notes", task.Notes);
            writer.WriteBoolean("IsCompleted", task.IsCompleted);
            writer.WriteBoolean("IsImportant", task.IsImportant);
            writer.WriteBoolean("IsMyDay", task.IsMyDay);
            WriteNullableNumber(writer, "DueDate", task.DueDate?.Ticks);
            WriteNullableNumber(writer, "Reminder", task.Reminder?.Ticks);
            WriteNullableNumber(writer, "CompletedAt", task.CompletedAt?.Ticks);
            writer.WriteNumber("CreatedAt", task.CreatedAt.Ticks);
            writer.WriteString("RepeatKey", task.RepeatKey);
            writer.WriteString("GroupName", task.GroupName);
            writer.WriteNumber("Priority", (int)task.Priority);
            writer.WriteStartArray("Steps");
            foreach (var step in task.Steps)
            {
                writer.WriteStartObject();
                writer.WriteString("Id", step.Id);
                writer.WriteString("Title", step.Title);
                writer.WriteBoolean("IsCompleted", step.IsCompleted);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("Attachments");
            foreach (var attachment in task.Attachments)
            {
                writer.WriteStartObject();
                writer.WriteString("Id", attachment.Id);
                writer.WriteString("FileName", attachment.FileName);
                writer.WriteString("SizeText", attachment.SizeText);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
        task.UpdatedAtUtc = TrackChange(connection, transaction, "Tasks", "Task", task.Id, hash);
        using (var command = CreateCommand(connection, transaction, """
            INSERT INTO Tasks(Id, ListId, Title, Notes, IsCompleted, IsImportant, IsMyDay, DueDateTicks, ReminderTicks,
                CompletedAtTicks, CreatedAtTicks, RepeatKey, UpdatedAtUtcTicks, ContentHash, GroupName, Priority)
            VALUES ($id, $listId, $title, $notes, $completed, $important, $myDay, $due, $reminder, $completedAt,
                $created, $repeat, $updated, $hash, $groupName, $priority)
            ON CONFLICT(Id) DO UPDATE SET ListId=$listId, Title=$title, Notes=$notes, IsCompleted=$completed,
                IsImportant=$important, IsMyDay=$myDay, DueDateTicks=$due, ReminderTicks=$reminder,
                CompletedAtTicks=$completedAt, CreatedAtTicks=$created, RepeatKey=$repeat,
                UpdatedAtUtcTicks=$updated, ContentHash=$hash, GroupName=$groupName, Priority=$priority;
            """))
        {
            command.Parameters.AddWithValue("$id", task.Id);
            command.Parameters.AddWithValue("$listId", task.ListId);
            command.Parameters.AddWithValue("$title", task.Title);
            command.Parameters.AddWithValue("$notes", task.Notes);
            command.Parameters.AddWithValue("$completed", task.IsCompleted);
            command.Parameters.AddWithValue("$important", task.IsImportant);
            command.Parameters.AddWithValue("$myDay", task.IsMyDay);
            AddNullableTicks(command, "$due", task.DueDate);
            AddNullableTicks(command, "$reminder", task.Reminder);
            AddNullableTicks(command, "$completedAt", task.CompletedAt);
            command.Parameters.AddWithValue("$created", UtcTicks(task.CreatedAt));
            command.Parameters.AddWithValue("$repeat", task.RepeatKey);
            command.Parameters.AddWithValue("$groupName", task.GroupName);
            command.Parameters.AddWithValue("$priority", (int)task.Priority);
            command.Parameters.AddWithValue("$updated", UtcTicks(task.UpdatedAtUtc));
            command.Parameters.AddWithValue("$hash", hash);
            command.ExecuteNonQuery();
        }

        using (var command = CreateCommand(connection, transaction, "DELETE FROM Steps WHERE TaskId = $id; DELETE FROM Attachments WHERE TaskId = $id;"))
        {
            command.Parameters.AddWithValue("$id", task.Id);
            command.ExecuteNonQuery();
        }

        for (var index = 0; index < task.Steps.Count; index++)
        {
            var step = task.Steps[index];
            using var command = CreateCommand(connection, transaction, "INSERT INTO Steps(Id, TaskId, Title, IsCompleted, Position) VALUES ($id, $taskId, $title, $completed, $position);");
            command.Parameters.AddWithValue("$id", step.Id);
            command.Parameters.AddWithValue("$taskId", task.Id);
            command.Parameters.AddWithValue("$title", step.Title);
            command.Parameters.AddWithValue("$completed", step.IsCompleted);
            command.Parameters.AddWithValue("$position", index);
            command.ExecuteNonQuery();
        }

        for (var index = 0; index < task.Attachments.Count; index++)
        {
            var attachment = task.Attachments[index];
            using var command = CreateCommand(connection, transaction, "INSERT INTO Attachments(Id, TaskId, FileName, SizeText, Position) VALUES ($id, $taskId, $name, $size, $position);");
            command.Parameters.AddWithValue("$id", attachment.Id);
            command.Parameters.AddWithValue("$taskId", task.Id);
            command.Parameters.AddWithValue("$name", attachment.FileName);
            command.Parameters.AddWithValue("$size", attachment.SizeText);
            command.Parameters.AddWithValue("$position", index);
            command.ExecuteNonQuery();
        }
    }

    private static DateTime TrackChange(SqliteConnection connection, SqliteTransaction transaction, string table, string entityType, string entityId, string hash)
    {
        using var command = CreateCommand(connection, transaction, $"SELECT ContentHash, UpdatedAtUtcTicks FROM {table} WHERE Id = $id;");
        command.Parameters.AddWithValue("$id", entityId);
        using var reader = command.ExecuteReader();
        if (reader.Read() && reader.GetString(0) == hash)
            return UtcDate(reader.GetInt64(1));

        var changedAt = DateTime.UtcNow;
        reader.Close();
        using var outbox = CreateCommand(connection, transaction, "INSERT INTO SyncOutbox(ChangeId, EntityType, EntityId, Operation, ChangedAtUtcTicks, PayloadVersion) VALUES ($changeId, $type, $entityId, 'upsert', $changedAt, 1);");
        outbox.Parameters.AddWithValue("$changeId", Guid.NewGuid().ToString("N"));
        outbox.Parameters.AddWithValue("$type", entityType);
        outbox.Parameters.AddWithValue("$entityId", entityId);
        outbox.Parameters.AddWithValue("$changedAt", changedAt.Ticks);
        outbox.ExecuteNonQuery();
        return changedAt;
    }

    private static void TrackDeletedEntities(SqliteConnection connection, SqliteTransaction transaction, string table, string entityType, IEnumerable<string> currentIds)
    {
        var ids = currentIds.ToHashSet(StringComparer.Ordinal);
        var existingIds = new List<string>();
        using (var select = CreateCommand(connection, transaction, $"SELECT Id FROM {table};"))
        using (var reader = select.ExecuteReader())
            while (reader.Read())
                existingIds.Add(reader.GetString(0));

        foreach (var id in existingIds.Where(id => !ids.Contains(id)))
        {
            using var outbox = CreateCommand(connection, transaction, "INSERT INTO SyncOutbox(ChangeId, EntityType, EntityId, Operation, ChangedAtUtcTicks, PayloadVersion) VALUES ($changeId, $type, $entityId, 'delete', $changedAt, 1);");
            outbox.Parameters.AddWithValue("$changeId", Guid.NewGuid().ToString("N"));
            outbox.Parameters.AddWithValue("$type", entityType);
            outbox.Parameters.AddWithValue("$entityId", id);
            outbox.Parameters.AddWithValue("$changedAt", DateTime.UtcNow.Ticks);
            outbox.ExecuteNonQuery();
        }

        if (existingIds.Count > 0)
        {
            using var delete = CreateCommand(connection, transaction, $"DELETE FROM {table} WHERE Id NOT IN ({string.Join(",", ids.Select((_, index) => "$id" + index))});");
            var index = 0;
            foreach (var id in ids)
                delete.Parameters.AddWithValue("$id" + index++, id);
            if (ids.Count == 0)
                delete.CommandText = $"DELETE FROM {table};";
            delete.ExecuteNonQuery();
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> Settings(AppState state)
    {
        yield return new("UserName", state.UserName);
        yield return new("UserEmail", state.UserEmail);
        yield return new("Theme", state.Theme);
        yield return new("UseSystemAccent", state.UseSystemAccent.ToString());
        yield return new("LastOpenedDate", state.LastOpenedDate);
        yield return new("MinimizeToTray", state.MinimizeToTray.ToString());
        yield return new("StartWithSystem", state.StartWithSystem.ToString());
        yield return new("ShowMyDay", state.ShowMyDay.ToString());
        yield return new("ShowImportant", state.ShowImportant.ToString());
        yield return new("ShowPlanned", state.ShowPlanned.ToString());
        yield return new("ShowAll", state.ShowAll.ToString());
        yield return new("ShowAssigned", state.ShowAssigned.ToString());
        yield return new("ReminderNotifications", state.ReminderNotifications.ToString());
        yield return new("DailySummary", state.DailySummary.ToString());
        yield return new("CompletionChime", state.CompletionChime.ToString());
    }

    private static void ReadSetting(AppState state, string key, string value)
    {
        switch (key)
        {
            case "UserName": state.UserName = value; break;
            case "UserEmail": state.UserEmail = value; break;
            case "Theme": state.Theme = value; break;
            case "UseSystemAccent": state.UseSystemAccent = bool.Parse(value); break;
            case "LastOpenedDate": state.LastOpenedDate = value; break;
            case "MinimizeToTray": state.MinimizeToTray = bool.Parse(value); break;
            case "StartWithSystem": state.StartWithSystem = bool.Parse(value); break;
            case "ShowMyDay": state.ShowMyDay = bool.Parse(value); break;
            case "ShowImportant": state.ShowImportant = bool.Parse(value); break;
            case "ShowPlanned": state.ShowPlanned = bool.Parse(value); break;
            case "ShowAll": state.ShowAll = bool.Parse(value); break;
            case "ShowAssigned": state.ShowAssigned = bool.Parse(value); break;
            case "ReminderNotifications": state.ReminderNotifications = bool.Parse(value); break;
            case "DailySummary": state.DailySummary = bool.Parse(value); break;
            case "CompletionChime": state.CompletionChime = bool.Parse(value); break;
        }
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static string Hash(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            write(writer);
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }
    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, long? value)
    {
        if (value.HasValue)
            writer.WriteNumber(name, value.Value);
        else
            writer.WriteNull(name);
    }

    private static long UtcTicks(DateTime value) => value.ToUniversalTime().Ticks;
    private static DateTime UtcDate(long ticks) => new(ticks, DateTimeKind.Utc);
    private static DateTime LocalDate(long ticks) => new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();

    private static DateTime? NullableLocalDate(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : LocalDate(reader.GetInt64(ordinal));

    private static void AddNullableTicks(SqliteCommand command, string name, DateTime? value) =>
        command.Parameters.AddWithValue(name, value.HasValue ? UtcTicks(value.Value) : DBNull.Value);
}
