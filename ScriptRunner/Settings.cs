/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using System;
using System.Linq;
using System.Text.Json;
using Spectre.Console;

namespace Dnp.ScriptRunner
{
    // Settings storage: saved connections/directories per provider plus embedded-file and logging options.
    public class Settings
    {
        private const string SettingsFileName = "script-runner-settings.json";

        public Dictionary<string, List<string>> Connections { get; set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> Directories { get; set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string>? EmbeddedFileMarkers { get; set; } = null;
        public bool EnableEmbeddedTypeDetection { get; set; } = true;

        /// <summary>Treat INSERT INTO Workflows statements with embedded files as upserts keyed on Name.</summary>
        public bool EnableWorkflowUpsert { get; set; }

        /// <summary>Folder for run logs. Null writes the log into the scripts directory.</summary>
        public string? LogDirectory { get; set; }

        // User settings live in the per-user application data folder (%APPDATA%\ScriptRunner on Windows,
        // ~/.config/ScriptRunner on Linux) so the app works when installed to a read-only location.
        public static string SettingsDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScriptRunner");

        public static string SettingsPath => Path.Combine(SettingsDirectory, SettingsFileName);

        // Older versions kept user settings next to the executable; still read them if no user file exists yet.
        private static string LegacySettingsPath => Path.Combine(AppContext.BaseDirectory, SettingsFileName);
        private static string AppSettingsPath => Path.Combine(AppContext.BaseDirectory, "appsettings.json");

        public static Settings Load()
        {
            foreach (var path in new[] { SettingsPath, LegacySettingsPath, AppSettingsPath })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var json = File.ReadAllText(path);
                    var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    return JsonSerializer.Deserialize<Settings>(json, opts) ?? new Settings();
                }
                catch (Exception ex)
                {
                    AnsiConsole.MarkupLine($"[yellow]Could not read settings file {Markup.Escape(path)}: {Markup.Escape(ex.Message)}[/]");
                }
            }

            return new Settings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(SettingsDirectory);
                var opts = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, opts));
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[yellow]Could not save settings to {Markup.Escape(SettingsPath)}: {Markup.Escape(ex.Message)}[/]");
            }
        }

        public List<string> GetConnections(string provider)
        {
            if (Connections.TryGetValue(provider, out var list)) return list;
            return new List<string>();
        }

        public List<string> GetDirectories(string provider)
        {
            if (Directories.TryGetValue(provider, out var list)) return list;
            return new List<string>();
        }

        public void AddConnection(string provider, string connection)
        {
            if (!Connections.TryGetValue(provider, out var list))
            {
                list = new List<string>();
                Connections[provider] = list;
            }
            if (!list.Contains(connection)) list.Add(connection);
        }

        public void AddDirectory(string provider, string directory)
        {
            if (!Directories.TryGetValue(provider, out var list))
            {
                list = new List<string>();
                Directories[provider] = list;
            }
            if (!list.Contains(directory)) list.Add(directory);
        }
    }
}
