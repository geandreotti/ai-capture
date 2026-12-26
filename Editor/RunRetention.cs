using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ChromeHypercube.AICapture
{
    /// <summary>What a cleanup deleted because the captures weighed too much, or would delete (applied = false).</summary>
    [Serializable]
    public class CleanupReport
    {
        public bool applied;
        public int files;
        public float megabytes;
        public float keptMegabytes;
        /// <summary>What leaves each folder, the heaviest first.</summary>
        public List<string> folders = new List<string>();
        /// <summary>Configured folders that were refused and files that could not be deleted.</summary>
        public List<string> problems = new List<string>();
    }

    /// <summary>
    /// Keeps captures from piling up. They are working copies: what matters is a golden (AICaptureGoldens/) or was put aside by a person.
    /// %TEMP%/ai-capture: per scenario keep the newest <see cref="KeepRuns"/> runs and drop older runs past <see cref="MaxAgeDays"/>; a run
    /// waiting for approval is kept (up to <see cref="PendingMaxAgeDays"/>); the last run is never touched; loose files and ad-hoc folders
    /// go after <see cref="MaxAgeDays"/>. On top of that, the temp folder and the project's own capture folders (settings) each stay under
    /// a weight: see <see cref="KeepUnder"/>. Runs by itself once per Editor session and before each scenario.
    /// </summary>
    public static class RunRetention
    {
        public const int KeepRuns = 3;
        public const int MaxAgeDays = 7;
        public const int PendingMaxAgeDays = 30;

        /// <summary>What was captured within this time may still be in use: it stays, whatever it weighs.</summary>
        public const int InUseDays = 1;
        /// <summary>A folder with this file inside never loses captures to the weight limit, nor anything below it.</summary>
        public const string KeepMarker = ".keep";

        private const string KeyCleaned = "AICapture.CleanedThisSession";

        private static readonly string[] KeepRootFiles = { "latest.txt" };
        private static readonly string[] CaptureTypes = { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".mp4", ".webm", ".mov" };
        private static readonly string[] ProtectedFolders = { "Assets", "Packages", "ProjectSettings", "UserSettings", "Library", ".git", "AICaptureGoldens" };

        [InitializeOnLoadMethod]
        private static void CleanOncePerSession()
        {
            if (Application.isBatchMode || SessionState.GetBool(KeyCleaned, false)) return; // batch mode: import workers and CI
            SessionState.SetBool(KeyCleaned, true);
            EditorApplication.delayCall += () => Clean(true);
        }

        /// <summary>Cleans the temp folder and the project's capture folders. apply = false deletes nothing: it reports what is over the weight.</summary>
        public static CleanupReport Clean(bool apply)
        {
            if (apply) Prune(CaptureRunner.OutputRoot, CaptureRunner.LastOutputDir);

            var settings = AICaptureSettings.instance;
            var report = new CleanupReport { applied = apply };
            KeepUnder(settings.capturesMaxMB, new[] { CaptureRunner.OutputRoot }, DateTime.Now, report, CaptureRunner.LastOutputDir);
            KeepUnder(settings.capturesMaxMB, ProjectFolders(Path.Combine(Application.dataPath, ".."), settings.captureFolders, report), DateTime.Now, report);
            if (apply && report.files > 0)
                Debug.Log($"[AICapture] Limpeza: {report.files} captura(s) antiga(s) apagada(s), {report.megabytes:0} MB a menos. Ficaram {report.keptMegabytes:0} MB.");
            if (report.problems.Count > 0)
                Debug.LogWarning("[AICapture] Limpeza: " + string.Join("; ", report.problems.Take(5)));
            return report;
        }

        /// <summary>
        /// Keeps the captures of these folders under maxMB all together: the oldest images and videos leave first. Never touched: what is
        /// younger than <see cref="InUseDays"/>, other kinds of file (zip, json, meshes), folders with a <see cref="KeepMarker"/> file, runs
        /// waiting for approval and keepDir (the last run). Adds to the report; deletes only when it is an applied one.
        /// </summary>
        public static void KeepUnder(int maxMB, IEnumerable<string> folders, DateTime now, CleanupReport report, string keepDir = null)
        {
            var captures = new Dictionary<string, (FileInfo file, string folder)>(); // by path: a folder listed twice counts once
            foreach (var root in folders.Select(f => new DirectoryInfo(f))) // its FullName: the temp path may come in the short form (USER~1)
            {
                try
                {
                    foreach (var file in CapturesIn(root, keepDir)) captures[file.FullName] = (file, root.FullName);
                }
                catch (Exception e)
                {
                    report.problems.Add($"{root.Name}: {e.Message}");
                }
            }

            long total = 0, kept = 0, limit = maxMB * 1048576L;
            var gone = new Dictionary<string, (int files, long bytes)>();
            foreach (var (file, folder) in captures.Values.OrderByDescending(c => c.file.LastWriteTime))
            {
                long bytes = file.Length;
                total += bytes;
                if (total <= limit || (now - file.LastWriteTime).TotalDays < InUseDays)
                {
                    kept += bytes;
                    continue;
                }
                try
                {
                    if (report.applied) Delete(file, folder);
                }
                catch (Exception e)
                {
                    report.problems.Add($"{file.Name}: {e.Message}"); // open in some program: the next cleanup takes it
                    kept += bytes;
                    continue;
                }
                string group = Path.GetFileName(folder) + "/" + file.FullName.Substring(folder.Length + 1).Split(Path.DirectorySeparatorChar)[0];
                gone.TryGetValue(group, out var sum);
                gone[group] = (sum.files + 1, sum.bytes + bytes);
            }

            report.files += gone.Values.Sum(g => g.files);
            report.megabytes += gone.Values.Sum(g => g.bytes) / 1048576f;
            report.keptMegabytes += kept / 1048576f;
            report.folders.AddRange(gone.OrderByDescending(g => g.Value.bytes)
                .Select(g => $"{g.Key}: {g.Value.files} arquivo(s), {g.Value.bytes / 1048576f:0.0} MB"));
        }

        /// <summary>Full paths of the configured capture folders; the ones that may not be cleaned become problems in the report.</summary>
        public static List<string> ProjectFolders(string projectRoot, IEnumerable<string> folders, CleanupReport report)
        {
            var paths = new List<string>();
            foreach (var folder in folders)
            {
                string path = CaptureFolder(projectRoot, folder);
                if (path != null) paths.Add(path);
                else report.problems.Add($"\"{folder}\" não pode ser limpa (fora do projeto ou pasta protegida)");
            }
            return paths;
        }

        /// <summary>Full path of a capture folder, or null when it may not be cleaned: outside the project, its root, or a folder that Unity, Git or the goldens own.</summary>
        public static string CaptureFolder(string projectRoot, string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            char slash = Path.DirectorySeparatorChar;
            string root = Path.GetFullPath(projectRoot).TrimEnd(slash) + slash;
            string full;
            try { full = Path.GetFullPath(Path.Combine(root, folder.Trim())).TrimEnd(slash); }
            catch (Exception) { return null; } // not a path at all
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            string top = full.Substring(root.Length).Split(slash)[0];
            return ProtectedFolders.Contains(top, StringComparer.OrdinalIgnoreCase) ? null : full;
        }

        private static IEnumerable<FileInfo> CapturesIn(DirectoryInfo dir, string keepDir)
        {
            bool link = dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint); // may lead anywhere
            bool keep = File.Exists(Path.Combine(dir.FullName, KeepMarker)) || IsPending(dir.FullName) ||
                        !string.IsNullOrEmpty(keepDir) && dir.FullName == Path.GetFullPath(keepDir);
            if (!dir.Exists || link || keep) return Enumerable.Empty<FileInfo>();
            return dir.GetFiles().Where(f => CaptureTypes.Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
                .Concat(dir.GetDirectories().SelectMany(d => CapturesIn(d, keepDir)));
        }

        /// <summary>Deletes a capture and the folders it leaves empty, up to the capture folder itself.</summary>
        private static void Delete(FileInfo file, string captureFolder)
        {
            file.Delete();
            try
            {
                for (var dir = file.Directory; dir.FullName.Length > captureFolder.Length && !dir.EnumerateFileSystemInfos().Any(); dir = dir.Parent)
                    dir.Delete();
            }
            catch (IOException) { } // the empty folder is open somewhere; the capture itself is gone
        }

        [MenuItem("Tools/AI Capture/Limpar capturas antigas…", false, 4)]
        private static void MenuClean()
        {
            var plan = Clean(false);
            string title = "AI Capture: limpar capturas";
            if (plan.files == 0)
            {
                EditorUtility.DisplayDialog(title, $"Nada para apagar: as capturas somam {plan.keptMegabytes:0} MB. As pastas e o limite ficam em Project Settings → AI Capture.", "OK");
                return;
            }
            string list = string.Join("\n", plan.folders.Take(12)) + (plan.folders.Count > 12 ? $"\ne mais {plan.folders.Count - 12} pasta(s)" : "");
            if (EditorUtility.DisplayDialog(title, $"Apagar {plan.files} captura(s), {plan.megabytes:0} MB? Ficam {plan.keptMegabytes:0} MB. Não dá para desfazer.\n\n{list}", "Apagar", "Cancelar"))
                Clean(true);
        }

        /// <summary>Pure rule: which run folder names (yyyyMMdd_HHmmss_locale) of one scenario to delete.</summary>
        public static List<string> RunsToDelete(IEnumerable<string> runNames, DateTime now, Func<string, bool> isPending, string keep)
        {
            var runs = runNames.Where(n => RunTime(n).HasValue).OrderByDescending(n => n, StringComparer.Ordinal).ToList();
            var delete = new List<string>();
            for (int i = 0; i < runs.Count; i++)
            {
                string name = runs[i];
                if (name == keep) continue;
                double ageDays = (now - RunTime(name).Value).TotalDays;
                bool pending = isPending != null && isPending(name);
                if (pending ? ageDays > PendingMaxAgeDays : (i >= KeepRuns || ageDays > MaxAgeDays))
                    delete.Add(name);
            }
            return delete;
        }

        /// <summary>The run's start time from its folder name, or null when the name is not a run folder.</summary>
        public static DateTime? RunTime(string runName)
        {
            if (string.IsNullOrEmpty(runName) || runName.Length < 15) return null;
            return DateTime.TryParseExact(runName.Substring(0, 15), "yyyyMMdd_HHmmss", null,
                System.Globalization.DateTimeStyles.None, out var t) ? t : (DateTime?)null;
        }

        /// <summary>Applies the rules to <paramref name="root"/>. Never throws: cleanup must not break a capture run.</summary>
        public static void Prune(string root, string keepDir)
        {
            try
            {
                if (!Directory.Exists(root)) return;
                var now = DateTime.Now;
                int removed = 0;
                string keepFull = string.IsNullOrEmpty(keepDir) ? "" : Path.GetFullPath(keepDir);

                foreach (var dir in Directory.GetDirectories(root))
                {
                    var runs = Directory.GetDirectories(dir).Select(Path.GetFileName).ToList();
                    if (!runs.Any(r => RunTime(r).HasValue)) continue; // an ad-hoc folder: goes whole, below
                    string keep = keepFull.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar) ? Path.GetFileName(keepFull) : null;
                    foreach (var name in RunsToDelete(runs, now, n => IsPending(Path.Combine(dir, n)), keep))
                    {
                        Directory.Delete(Path.Combine(dir, name), true);
                        removed++;
                    }
                    removed += DeleteOldExtras(dir, now);
                }
                removed += DeleteOldExtras(root, now);

                if (removed > 0) Debug.Log($"[AICapture] Limpeza: {removed} execução(ões)/arquivo(s) antigos removidos de {root}");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AICapture] Limpeza da pasta de saída falhou: {e.Message}");
            }
        }

        /// <summary>Deletes what some tool or agent dropped in folder and nobody touched for <see cref="MaxAgeDays"/>: loose files and folders without runs.</summary>
        private static int DeleteOldExtras(string folder, DateTime now)
        {
            int removed = 0;
            foreach (var dir in Directory.GetDirectories(folder))
            {
                bool hasRuns = RunTime(Path.GetFileName(dir)).HasValue || Directory.GetDirectories(dir).Any(d => RunTime(Path.GetFileName(d)).HasValue);
                if (hasRuns || (now - LastWrite(dir)).TotalDays <= MaxAgeDays) continue;
                Directory.Delete(dir, true);
                removed++;
            }
            foreach (var file in Directory.GetFiles(folder))
            {
                if (KeepRootFiles.Contains(Path.GetFileName(file)) || (now - File.GetLastWriteTime(file)).TotalDays <= MaxAgeDays) continue;
                File.Delete(file);
                removed++;
            }
            return removed;
        }

        /// <summary>Deletes one run folder after all its captures became goldens.</summary>
        public static void DeleteRun(string runDir)
        {
            try
            {
                if (Directory.Exists(runDir)) Directory.Delete(runDir, true);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AICapture] Não consegui apagar a execução aprovada {runDir}: {e.Message}");
            }
        }

        private static bool IsPending(string runDir)
        {
            string report = Path.Combine(runDir, "regression_report.json");
            return File.Exists(report) && File.ReadAllText(report).Contains("\"needs_approval\"");
        }

        private static DateTime LastWrite(string dir)
        {
            var latest = Directory.GetLastWriteTime(dir);
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var t = File.GetLastWriteTime(f);
                if (t > latest) latest = t;
            }
            return latest;
        }
    }
}
