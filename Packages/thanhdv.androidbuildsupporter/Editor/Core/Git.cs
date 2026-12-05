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

    /// <summary>A build's tag: qa/1.0.0-1000008 or release/1.0.0-1000012 on the build's commit, its message the changelog.</summary>
    internal sealed class GitTag
    {
        public string Name;
        public string Message;
    }

    /// <summary>The git commands the builds and the changelog need, run in the project folder with the git on the PATH.</summary>
    internal static class Git
    {
        /// <summary>The file a build commit holds: the version code the build uses.</summary>
        public const string BuildFile = "ProjectSettings/ProjectSettings.asset";

        private static readonly Regex HashPattern = new Regex("^[0-9a-f]{7,40}$");
        private static readonly Regex TagPattern = new Regex(@"^(qa|release)/[0-9.]+-(\d+)$");
        private static readonly Regex BuildSubject = new Regex(@"^Build (QA|Release) [0-9.]+ \(\d+\)$");

        /// <summary>Also keeps a hash read from git's output from being taken as an option.</summary>
        public static bool IsHash(string value) => value != null && HashPattern.IsMatch(value);

        public static bool IsTag(string value) => value != null && TagPattern.IsMatch(value);

        public static string Short(string hash) => string.IsNullOrEmpty(hash) ? "" : hash.Substring(0, Math.Min(7, hash.Length));

        public static string TagName(BuildVariant variant, string version, int code) =>
            $"{(variant == BuildVariant.Release ? "release" : "qa")}/{version}-{code}";

        public static string BuildMessage(BuildVariant variant, string version, int code) =>
            $"Build {(variant == BuildVariant.Release ? "Release" : "QA")} {version} ({code})";

        /// <summary>A commit made by a build, which only records the version code: not a change to report.</summary>
        public static bool IsBuildCommit(GitCommit commit, IEnumerable<string> files) =>
            BuildSubject.IsMatch(commit.Subject ?? "") && files.All(f => f == BuildFile);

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

        /// <returns>The working tree's changes as git status prints them ("XY path"), or why git could not list them.</returns>
        public static async Task<(List<string> changes, string error)> StatusAsync()
        {
            ProcessResult result = await RunAsync("status", "--porcelain");
            if (result.ExitCode == ProcessRunner.ExitNotStarted) return (new List<string>(), "git not found. Install git and make sure it is on the PATH.");
            if (!result.Succeeded) return (new List<string>(), result.Tail(2));
            return (Lines(result.Output).ToList(), null);
        }

        /// <summary>The path of a git status line, without the quotes git puts around unusual names.</summary>
        public static string PathOf(string status) => status.Length > 3 ? status.Substring(3).Trim('"') : status;

        /// <summary>
        /// The commits reachable from <paramref name="head"/> and not from <paramref name="since"/> (each a commit or a
        /// build tag), newest first and without merges, at most <paramref name="max"/>.
        /// </summary>
        public static async Task<List<GitCommit>> LogAsync(string since, string head, int max)
        {
            if (!(IsHash(head) || IsTag(head)) || !(IsHash(since) || IsTag(since))) throw new ArgumentException("Not a commit or a build tag.");
            ProcessResult result = await RunAsync("log", "--no-merges", "--format=%x1e%H%x1f%s%x1f%b", "-n", max.ToString(), since + ".." + head);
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

        /// <summary>Stages every change (git add -A) and commits it; hooks run as usual.</summary>
        /// <returns>Null when committed, otherwise git's answer.</returns>
        public static async Task<string> CommitAllAsync(string message)
        {
            ProcessResult add = await RunAsync(120000, "add", "-A");
            if (!add.Succeeded) return add.Tail(3);
            return await WithMessageFileAsync(message, async file =>
            {
                ProcessResult commit = await RunAsync(120000, "commit", "-F", file);
                return commit.Succeeded ? null : commit.Tail(4);
            });
        }

        /// <summary>
        /// Commits <see cref="BuildFile"/> on its own, leaving anything else staged as it is; hooks run as usual.
        /// Nothing is committed when it did not change.
        /// </summary>
        /// <returns>Null when committed or unchanged, otherwise git's answer.</returns>
        public static async Task<string> CommitBuildFileAsync(string message)
        {
            ProcessResult status = await RunAsync("status", "--porcelain", "--", BuildFile);
            if (!status.Succeeded) return status.Tail(2);
            if (!Lines(status.Output).Any()) return null;
            ProcessResult commit = await RunAsync(120000, "commit", "-m", message, "--", BuildFile);
            return commit.Succeeded ? null : commit.Tail(4);
        }

        /// <returns>The build tag matching <paramref name="pattern"/> nearest to HEAD in its history, or null when there is none.</returns>
        public static async Task<string> NearestTagAsync(string pattern)
        {
            ProcessResult result = await RunAsync("describe", "--tags", "--abbrev=0", "--match", pattern, "HEAD");
            return result.Succeeded ? Lines(result.Output).FirstOrDefault(IsTag) : null;
        }

        /// <summary>
        /// The build tags starting with <paramref name="prefix"/> in HEAD's history but not in <paramref name="after"/>'s,
        /// oldest first, with their messages.
        /// </summary>
        public static async Task<List<GitTag>> TagsAsync(string prefix, string after)
        {
            if (!IsTag(after)) throw new ArgumentException("Not a build tag.");
            ProcessResult result = await RunAsync("for-each-ref", "--merged", "HEAD", "--no-merged", after, "--sort=creatordate",
                "--format=%1e%(refname:strip=2)%1f%(contents)", "refs/tags/" + prefix);
            if (!result.Succeeded) throw new InvalidOperationException("git for-each-ref failed: " + result.Tail(2));
            return result.Output.Replace("\r", "").Split('\x1e').Skip(1)
                .Select(entry => entry.Split(new[] { '\x1f' }, 2))
                .Where(parts => parts.Length == 2 && IsTag(parts[0].Trim()))
                .Select(parts => new GitTag { Name = parts[0].Trim(), Message = parts[1].Trim() })
                .ToList();
        }

        /// <returns>The version codes of every build tag, or null outside a git repository.</returns>
        public static async Task<HashSet<int>> TaggedCodesAsync()
        {
            ProcessResult result = await RunAsync("for-each-ref", "--format=%(refname:strip=2)", "refs/tags/qa", "refs/tags/release");
            if (!result.Succeeded) return null;
            var codes = new HashSet<int>();
            foreach (string name in Lines(result.Output))
            {
                Match match = TagPattern.Match(name);
                if (match.Success && int.TryParse(match.Groups[2].Value, out int code)) codes.Add(code);
            }
            return codes;
        }

        /// <summary>Puts an annotated tag on a commit, its message kept exactly as given.</summary>
        /// <returns>Null when tagged, otherwise git's answer.</returns>
        public static async Task<string> TagAsync(string name, string commit, string message)
        {
            if (!IsTag(name) || !IsHash(commit)) return "Not a build tag or commit.";
            return await WithMessageFileAsync(message, async file =>
            {
                ProcessResult tag = await RunAsync("tag", "-a", "--cleanup=verbatim", "-F", file, name, commit);
                return tag.Succeeded ? null : tag.Tail(3);
            });
        }

        /// <summary>
        /// Turns on push.followTags in this repository, unless it was set either way, so pushing a branch also pushes
        /// the build tags on it.
        /// </summary>
        /// <returns>True when it was turned on now.</returns>
        public static async Task<bool> FollowTagsAsync()
        {
            ProcessResult get = await RunAsync("config", "--get", "push.followTags");
            // Exit code 1: not set.
            if (get.ExitCode != 1) return false;
            return (await RunAsync("config", "push.followTags", "true")).Succeeded;
        }

        /// <summary>The message goes through a file: no quoting or length limit on the command line.</summary>
        private static async Task<string> WithMessageFileAsync(string message, Func<string, Task<string>> run)
        {
            string file = Path.Combine(Path.GetTempPath(), "abs-git-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(file, message, new UTF8Encoding(false));
            try
            {
                return await run(file);
            }
            finally
            {
                File.Delete(file);
            }
        }
    }
}
