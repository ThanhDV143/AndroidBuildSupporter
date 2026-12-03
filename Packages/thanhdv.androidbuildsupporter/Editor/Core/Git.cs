using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ThanhDV.AndroidBuildSupporter
{
    internal sealed class GitCommit
    {
        public string Hash;
        public string Subject;
        public string Body;
    }

    /// <summary>The git commands the changelog needs, run in the project folder with the git on the PATH.</summary>
    internal static class Git
    {
        /// <summary>Files every build changes itself (version code, last built commits): never work left uncommitted.</summary>
        public static readonly string[] BuildFiles =
        {
            "ProjectSettings/ProjectSettings.asset",
            "ProjectSettings/ThanhDV.AndroidBuildSupporter.asset"
        };

        private static readonly Regex HashPattern = new Regex("^[0-9a-f]{7,40}$");

        /// <summary>Also keeps a hash read from a committed file from being taken as an option.</summary>
        public static bool IsHash(string value) => value != null && HashPattern.IsMatch(value);

        public static string Short(string hash) => string.IsNullOrEmpty(hash) ? "" : hash.Substring(0, Math.Min(7, hash.Length));

        private static Task<ProcessResult> RunAsync(int timeoutMs, params string[] arguments) =>
            ProcessRunner.RunAsync("git", new[] { "-c", "core.quotepath=false" }.Concat(arguments), timeoutMs: timeoutMs, workingDirectory: AndroidTools.ProjectRoot);

        private static Task<ProcessResult> RunAsync(params string[] arguments) => RunAsync(30000, arguments);

        private static IEnumerable<string> Lines(string output) =>
            output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);

        /// <returns>HEAD's hash, or null outside a git repository and before the first commit.</returns>
        public static async Task<string> HeadAsync()
        {
            ProcessResult result = await RunAsync("rev-parse", "--verify", "-q", "HEAD");
            string hash = Lines(result.Output).FirstOrDefault();
            return result.Succeeded && IsHash(hash) ? hash : null;
        }

        public static async Task<bool> ExistsAsync(string hash) =>
            IsHash(hash) && (await RunAsync("cat-file", "-e", hash + "^{commit}")).Succeeded;

        /// <returns>The working tree's changes as git status prints them ("XY path"), or why git could not list them.</returns>
        public static async Task<(List<string> changes, string error)> StatusAsync()
        {
            ProcessResult result = await RunAsync("status", "--porcelain");
            if (result.ExitCode == ProcessRunner.ExitNotStarted) return (new List<string>(), "git not found. Install git and make sure it is on the PATH.");
            if (!result.Succeeded) return (new List<string>(), result.Tail(2));
            return (Lines(result.Output).ToList(), null);
        }

        /// <summary>Changed files other than <see cref="BuildFiles"/>.</summary>
        public static async Task<List<string>> UncommittedAsync()
        {
            var (changes, error) = await StatusAsync();
            if (error != null) return new List<string>();
            return changes.Where(c => c.Length > 3 && !BuildFiles.Contains(c.Substring(3).Trim('"'))).ToList();
        }

        /// <summary>
        /// The commits reachable from <paramref name="head"/> and not from <paramref name="since"/>, newest first and
        /// without merges, at most <paramref name="max"/>; the last <paramref name="max"/> commits when since is null.
        /// </summary>
        public static async Task<List<GitCommit>> LogAsync(string since, string head, int max)
        {
            if (!IsHash(head) || (since != null && !IsHash(since))) throw new ArgumentException("Not a commit hash.");
            ProcessResult result = await RunAsync("log", "--no-merges", "--format=%x1e%H%x1f%s%x1f%b", "-n", max.ToString(),
                since == null ? head : since + ".." + head);
            if (!result.Succeeded) throw new InvalidOperationException("git log failed: " + result.Tail(2));
            return result.Output.Replace("\r", "").Split('\x1e').Skip(1)
                .Select(entry => entry.Split('\x1f'))
                .Where(parts => parts.Length >= 3 && IsHash(parts[0].Trim()))
                .Select(parts => new GitCommit { Hash = parts[0].Trim(), Subject = parts[1].Trim(), Body = parts[2].Trim() })
                .ToList();
        }

        /// <returns>The files a commit changed, as status letter and path.</returns>
        public static async Task<List<(char status, string path)>> FilesAsync(string hash)
        {
            ProcessResult result = await RunAsync("show", "--format=", "--name-status", "--no-renames", hash);
            if (!result.Succeeded) throw new InvalidOperationException("git show failed: " + result.Tail(2));
            return Lines(result.Output)
                .Select(l => l.Split('\t'))
                .Where(p => p.Length >= 2 && p[0].Length > 0)
                .Select(p => (p[0][0], p[p.Length - 1]))
                .ToList();
        }

        /// <returns>The commit's diff of the given files, with 2 lines of context.</returns>
        public static async Task<string> DiffAsync(string hash, IEnumerable<string> paths)
        {
            var arguments = new List<string> { "show", "--format=", "--no-color", "--no-renames", "--no-ext-diff", "-U2", hash, "--" };
            arguments.AddRange(paths);
            ProcessResult result = await RunAsync(arguments.ToArray());
            if (!result.Succeeded) throw new InvalidOperationException("git show failed: " + result.Tail(2));
            return result.Output.Replace("\r", "");
        }

        /// <returns>True when <see cref="BuildFiles"/> have no uncommitted change; false also outside a git repository.</returns>
        public static async Task<bool> BuildFilesCleanAsync()
        {
            ProcessResult result = await RunAsync(new[] { "status", "--porcelain", "--" }.Concat(BuildFiles).ToArray());
            return result.Succeeded && !Lines(result.Output).Any();
        }

        /// <summary>Commits only <see cref="BuildFiles"/>, leaving anything else staged as it is; hooks run as usual.</summary>
        /// <returns>Null when committed or when they did not change, otherwise git's answer.</returns>
        public static async Task<string> CommitBuildFilesAsync(string message)
        {
            if (await BuildFilesCleanAsync()) return null;
            ProcessResult commit = await RunAsync(120000, new[] { "commit", "-m", message, "--" }.Concat(BuildFiles).ToArray());
            return commit.Succeeded ? null : commit.Tail(4);
        }

        /// <summary>Stages every change (git add -A) and commits it; hooks run as usual.</summary>
        /// <returns>Null when committed, otherwise git's answer.</returns>
        public static async Task<string> CommitAllAsync(string message)
        {
            ProcessResult add = await RunAsync(120000, "add", "-A");
            if (!add.Succeeded) return add.Tail(3);

            // The message goes through a file: no quoting or length limit on the command line.
            string file = Path.Combine(Path.GetTempPath(), "abs-commit-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(file, message, new UTF8Encoding(false));
            try
            {
                ProcessResult commit = await RunAsync(120000, "commit", "-F", file);
                return commit.Succeeded ? null : commit.Tail(4);
            }
            finally
            {
                File.Delete(file);
            }
        }
    }
}
