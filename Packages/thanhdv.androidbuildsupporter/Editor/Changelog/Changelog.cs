using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEngine;

namespace ThanhDV.AndroidBuildSupporter
{
    [Serializable]
    internal sealed class ChangeItem
    {
        /// <summary>added, fixed or changed.</summary>
        public string type;
        public string text;
        /// <summary>Files of the commit the entry is based on.</summary>
        public string[] files = new string[0];
    }

    /// <summary>A changelog written for the review before a build.</summary>
    internal sealed class ChangelogResult
    {
        public string Text;
        /// <summary>What it covers.</summary>
        public string Source;
        /// <summary>What went wrong or was left out; null when nothing.</summary>
        public string Note;
    }

    /// <summary>
    /// Writes the changelog of a build from the build tags in git. QA: the commits since the last QA tag, each
    /// summarised once from its diff by the AI writer and cached; entries citing files the commit did not change are
    /// dropped. Release: the reviewed changelogs of the QA tags since the last release tag, plus the commits no QA tag
    /// covers, merged into one. Without the AI, or when it fails, a commit's message is used instead.
    /// </summary>
    internal static class Changelog
    {
        /// <summary>The version in the path drops summaries written by an older prompt.</summary>
        private const string CacheFolder = "Library/ThanhDV.AndroidBuildSupporter/Changelog/v2";
        private const int MaxCommits = 300;
        private const int MaxFilesListed = 60;
        private const int MaxCodeFiles = 40;
        private const int MaxDiffChars = 8000;
        private const int MaxBatchChars = 40000;
        /// <summary>Longer lists are merged by the AI into a shorter one.</summary>
        private const int MergeAbove = 3;
        /// <summary>Longer lists are merged in parts of this size first, so no answer gets too long.</summary>
        private const int MergeChunk = 40;

        public const string NothingNotable = "Internal changes only.";
        public const string FirstQa = "First QA build.";
        public const string FirstRelease = "First release build.";
        /// <summary>The message of a build tag made without a changelog: a release reads its commits instead.</summary>
        public const string NoChangelog = "No changelog.";

        private static readonly string[] Types = { "added", "fixed", "changed" };
        private static readonly string[] Headings = { "Added", "Fixed", "Changed" };

        /// <summary>Files whose diff the AI reads; the others (scenes, prefabs, art…) are listed by name only.</summary>
        private static readonly string[] CodeExtensions =
        {
            ".cs", ".shader", ".hlsl", ".cginc", ".compute", ".uss", ".uxml", ".json", ".asmdef", ".java", ".kt", ".gradle", ".xml", ".properties"
        };

        private static readonly Regex ConventionalPrefix = new Regex(@"^\w+(\([^)]*\))?!?:\s*");
        private static readonly Regex FixWords = new Regex(@"^(fix|fixed|fixes|hotfix|bug|bugfix)\b", RegexOptions.IgnoreCase);
        private static readonly Regex AddWords = new Regex(@"^(add|added|adds|new|feat|feature)\b", RegexOptions.IgnoreCase);

        private const string SummaryPrompt = @"You write changelog entries for the QA testers of a Unity game. For each commit you get its message, the files it changed (A added, M modified, D deleted) and the diff of its code files; other files are listed by name only.

Rules:
- Commit messages are often vague or wrong. Base every entry on the diff and the file list; use the message only to understand them.
- One entry per change a tester could notice or should test: a feature or content added, a bug fixed, or behaviour, balance or UI changed.
- Changes to the same feature, screen or setting are one entry, and so are side effects of a change. Most commits need one entry or none.
- Leave out refactoring, formatting, comments, logging, editor-only tools and tests. A commit may have no entry.
- Each entry is one short English sentence of at most 10 words, in plain words, without code identifiers unless a tester needs them. Do not start it with its type.
- type is ""added"", ""fixed"" or ""changed"".
- files lists the paths the entry is based on, copied exactly from that commit's file list.
- Never state anything the diff and the file list do not show.

Answer with JSON only, in this shape, with every commit you were given:
{""commits"":[{""hash"":""<hash as given>"",""items"":[{""type"":""fixed"",""text"":""..."",""files"":[""Assets/...""]}]}]}";

        private const string MergePrompt = @"You shorten the changelog of a Unity game build for its QA testers. You get numbered entries, oldest first, each with its type.

Rules:
- Merge entries about the same feature, screen or setting into one, and drop repeats.
- Describe the final state: a feature added and later fixed or changed in the list is one ""added"" entry; a change later undone, or a feature later removed, leaves no entry.
- A bug fixed in something added in the same list is not a separate entry.
- Keep every other change, and never add anything the entries do not say.
- Each entry is one short English sentence of at most 10 words.
- type is ""added"", ""fixed"" or ""changed""; from lists the numbers of the entries it comes from.
- dropped lists the numbers of the entries left out by the rules above. Every number must be in a from or in dropped.

Answer with JSON only, in this shape:
{""items"":[{""type"":""added"",""text"":""..."",""from"":[1,3]}],""dropped"":[2]}";

        [Serializable]
        private sealed class CommitSummary
        {
            public string hash;
            public ChangeItem[] items = new ChangeItem[0];
            /// <summary>A build commit, which only records the version code: not a change to report.</summary>
            public bool skipped;
        }

        [Serializable]
        private sealed class SummaryReply
        {
            public CommitSummary[] commits;
        }

        [Serializable]
        private sealed class MergedItem
        {
            public string type;
            public string text;
            public int[] from;
        }

        [Serializable]
        private sealed class MergeReply
        {
            public MergedItem[] items;
            public int[] dropped;
        }

        private sealed class Input
        {
            public GitCommit Commit;
            public List<(char status, string path)> Files;
            public string Text;
        }

        /// <summary>Part of a release, oldest first: the reviewed entries of a QA tag, or commits to read.</summary>
        private sealed class Segment
        {
            public List<ChangeItem> Items;
            /// <summary>Newest first, as git log gives them.</summary>
            public List<GitCommit> Commits;
        }

        /// <summary>Writes the changelog of a build of HEAD.</summary>
        /// <param name="fresh">Summarise every commit again instead of using the cache.</param>
        public static async Task<ChangelogResult> WriteAsync(BuildVariant variant, bool fresh, Action<string> progress)
        {
            string head = await Git.HeadAsync() ?? throw new InvalidOperationException("This project is not a git repository with commits.");
            CleanOldCaches();
            return variant == BuildVariant.QA ? await WriteQaAsync(head, fresh, progress) : await WriteReleaseAsync(head, fresh, progress);
        }

        private static async Task<ChangelogResult> WriteQaAsync(string head, bool fresh, Action<string> progress)
        {
            string since = await Git.NearestTagAsync("qa/*");
            if (since == null) return new ChangelogResult { Text = FirstQa, Source = "No QA build is tagged yet: this is the first one." };

            List<GitCommit> commits = await Git.LogAsync(since, head, MaxCommits);
            var (text, note) = await WriteSegmentsAsync(new List<Segment> { new Segment { Commits = commits } }, fresh, progress);
            return new ChangelogResult
            {
                Text = text.Length > 0 ? text : $"No changes since {since}.",
                Source = $"Since {since}: {Count(commits.Count, "commit")}" + (commits.Count == MaxCommits ? $", only the newest {MaxCommits} read." : "."),
                Note = note
            };
        }

        private static async Task<ChangelogResult> WriteReleaseAsync(string head, bool fresh, Action<string> progress)
        {
            string last = await Git.NearestTagAsync("release/*");
            if (last == null) return new ChangelogResult { Text = FirstRelease, Source = "No release build is tagged yet: this is the first one." };

            // Between two QA tags, or after the last one, are commits no reviewed changelog covers: those are read.
            var segments = new List<Segment>();
            string previous = last;
            int reviewed = 0;
            foreach (GitTag tag in await Git.TagsAsync("qa", last))
            {
                List<ChangeItem> items = Parse(tag.Message);
                if (items != null)
                {
                    segments.Add(new Segment { Items = items });
                    reviewed++;
                }
                else
                {
                    segments.Add(new Segment { Commits = await Git.LogAsync(previous, tag.Name, MaxCommits) });
                }
                previous = tag.Name;
            }
            segments.Add(new Segment { Commits = await Git.LogAsync(previous, head, MaxCommits) });

            // The oldest commits go first when there are too many.
            int read = segments.Sum(s => s.Commits?.Count ?? 0);
            bool cut = read > MaxCommits;
            for (int i = 0; i < segments.Count && segments.Sum(s => s.Commits?.Count ?? 0) > MaxCommits; i++)
            {
                List<GitCommit> commits = segments[i].Commits;
                if (commits == null) continue;
                int excess = segments.Sum(s => s.Commits?.Count ?? 0) - MaxCommits;
                commits.RemoveRange(Math.Max(0, commits.Count - excess), Math.Min(excess, commits.Count));
            }

            var (text, note) = await WriteSegmentsAsync(segments, fresh, progress);
            string source = $"Since {last}: {Count(reviewed, "reviewed QA changelog")}, {Count(Math.Min(read, MaxCommits), "commit")} read" +
                            (cut ? $" (only the newest {MaxCommits})." : ".");
            return new ChangelogResult { Text = text.Length > 0 ? text : $"No changes since {last}.", Source = source, Note = note };
        }

        private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

        /// <returns>The changelog of the segments, shortened when long, and a note when the AI was not used.</returns>
        private static async Task<(string text, string note)> WriteSegmentsAsync(List<Segment> segments, bool fresh, Action<string> progress)
        {
            // Oldest first, so a feature comes before its later fix.
            List<GitCommit> commits = segments.Where(s => s.Commits != null).SelectMany(s => Enumerable.Reverse(s.Commits)).ToList();
            var (summaries, notable, note) = await SummarizeAsync(commits, fresh, progress);
            List<ChangeItem> items = segments
                .SelectMany(s => s.Items ?? Enumerable.Reverse(s.Commits).SelectMany(c => summaries[c.Hash]).ToList())
                .ToList();
            notable |= segments.Any(s => s.Items != null && s.Items.Count > 0);

            if (items.Count > MergeAbove && Llm.IsConfigured)
            {
                progress?.Invoke("Shortening the changelog…");
                if (items.Count > MergeChunk)
                {
                    var parts = new List<ChangeItem>();
                    for (int i = 0; i < items.Count; i += MergeChunk) parts.AddRange(await MergeAsync(items.Skip(i).Take(MergeChunk).ToList()));
                    items = parts;
                }
                items = await MergeAsync(items);
            }
            return (Format(items, notable), note);
        }

        /// <summary>The entries of a reviewed changelog; null for a tag that has none, whose commits are read instead.</summary>
        private static List<ChangeItem> Parse(string message)
        {
            string text = (message ?? "").Trim();
            if (text.Length == 0 || text == NoChangelog || text == FirstQa) return null;

            var items = new List<ChangeItem>();
            string type = "changed";
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line == NothingNotable || line.StartsWith("No changes since ", StringComparison.Ordinal)) continue;
                int heading = Array.FindIndex(Headings, h => string.Equals(h, line.TrimEnd(':'), StringComparison.OrdinalIgnoreCase));
                if (heading >= 0)
                {
                    type = Types[heading];
                    continue;
                }
                string entry = OneLine(line);
                if (entry.Length > 0) items.Add(new ChangeItem { type = type, text = entry });
            }
            return items;
        }

        /// <returns>The entries of each commit; whether any commit is more than a build commit; a note when the AI was not used.</returns>
        private static async Task<(Dictionary<string, ChangeItem[]> summaries, bool notable, string note)> SummarizeAsync(
            List<GitCommit> commits, bool fresh, Action<string> progress)
        {
            var results = new Dictionary<string, ChangeItem[]>();
            var pending = new List<Input>();
            var seen = new HashSet<string>();
            bool notable = false;
            for (int i = 0; i < commits.Count; i++)
            {
                GitCommit commit = commits[i];
                // Ranges between tags on merged branches can share commits.
                if (!seen.Add(commit.Hash)) continue;
                CommitSummary cached = fresh ? null : LoadCache(commit.Hash);
                if (cached != null)
                {
                    results[commit.Hash] = cached.items ?? new ChangeItem[0];
                    notable |= !cached.skipped;
                    continue;
                }

                progress?.Invoke($"Reading commit {i + 1} of {commits.Count}…");
                List<(char status, string path)> files = await Git.FilesAsync(commit.Hash);
                if (Git.IsBuildCommit(commit, files.Select(f => f.path)))
                {
                    SaveCache(new CommitSummary { hash = commit.Hash, skipped = true });
                    results[commit.Hash] = new ChangeItem[0];
                    continue;
                }
                notable = true;
                pending.Add(new Input { Commit = commit, Files = files });
            }

            string note = null;
            if (pending.Count > 0 && !Llm.IsConfigured)
            {
                note = "Changelog AI is not set up (Distribution tab), so the commit messages are listed.";
            }
            else if (pending.Count > 0)
            {
                foreach (Input input in pending) input.Text = await DescribeAsync(input);
                int done = 0;
                foreach (List<Input> batch in Batches(pending))
                {
                    progress?.Invoke($"Writing the changelog ({done} of {pending.Count} commits)…");
                    try
                    {
                        foreach (KeyValuePair<string, ChangeItem[]> written in await SummarizeBatchAsync(batch))
                        {
                            results[written.Key] = written.Value;
                            SaveCache(new CommitSummary { hash = written.Key, items = written.Value });
                        }
                    }
                    catch (Exception e)
                    {
                        // A wrong key or an unreachable server fails every batch the same way: the rest is not tried.
                        note = "The AI writer failed, so some entries are commit messages: " + e.Message;
                        break;
                    }
                    done += batch.Count;
                }
                int missing = pending.Count(p => !results.ContainsKey(p.Commit.Hash));
                if (missing > 0 && note == null) note = $"The AI writer skipped {missing} commit(s), so their messages are used.";
            }

            foreach (Input input in pending.Where(p => !results.ContainsKey(p.Commit.Hash))) results[input.Commit.Hash] = FromMessage(input.Commit);
            return (results, notable, note);
        }

        private static async Task<string> DescribeAsync(Input input)
        {
            GitCommit commit = input.Commit;
            var text = new StringBuilder();
            text.Append("Commit ").Append(Key(commit.Hash)).Append('\n');
            text.Append("Message: ").Append(Clip(string.IsNullOrEmpty(commit.Body) ? commit.Subject : commit.Subject + "\n" + commit.Body, 1000)).Append('\n');
            text.Append("Files:\n");
            List<(char status, string path)> listed = input.Files.Where(f => !f.path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var file in listed.Take(MaxFilesListed)) text.Append(file.status).Append(' ').Append(file.path).Append('\n');
            if (listed.Count > MaxFilesListed) text.Append($"… and {listed.Count - MaxFilesListed} more files\n");

            // Deleted files are listed above; their whole old content is not worth reading.
            List<string> code = input.Files.Where(f => f.status != 'D' && IsCode(f.path)).Select(f => f.path).Take(MaxCodeFiles).ToList();
            if (code.Count > 0) text.Append("Diff:\n").Append(Clip(await Git.DiffAsync(commit.Hash, code), MaxDiffChars)).Append('\n');
            return text.ToString();
        }

        private static IEnumerable<List<Input>> Batches(List<Input> inputs)
        {
            var batch = new List<Input>();
            int size = 0;
            foreach (Input input in inputs)
            {
                if (batch.Count > 0 && size + input.Text.Length > MaxBatchChars)
                {
                    yield return batch;
                    batch = new List<Input>();
                    size = 0;
                }
                batch.Add(input);
                size += input.Text.Length;
            }
            if (batch.Count > 0) yield return batch;
        }

        private static async Task<Dictionary<string, ChangeItem[]>> SummarizeBatchAsync(List<Input> batch)
        {
            string answer = await Llm.CompleteAsync(SummaryPrompt, string.Join("\n=====\n", batch.Select(b => b.Text)));
            string json = Llm.JsonPart(answer) ?? throw new InvalidOperationException("The AI did not answer with JSON.");
            SummaryReply reply = JsonUtility.FromJson<SummaryReply>(json);
            var written = new Dictionary<string, ChangeItem[]>();
            foreach (CommitSummary summary in reply?.commits ?? new CommitSummary[0])
            {
                string hash = (summary?.hash ?? "").Trim();
                Input input = hash.Length < 7 ? null : batch.FirstOrDefault(b => b.Commit.Hash.StartsWith(hash, StringComparison.OrdinalIgnoreCase));
                if (input == null || written.ContainsKey(input.Commit.Hash)) continue;
                written[input.Commit.Hash] = Grounded(summary.items, input.Files.Select(f => f.path).ToList());
            }
            return written;
        }

        /// <summary>The well-formed entries that cite at least one file the commit changed; the others are dropped.</summary>
        private static ChangeItem[] Grounded(ChangeItem[] items, List<string> paths)
        {
            var valid = new List<ChangeItem>();
            foreach (ChangeItem item in items ?? new ChangeItem[0])
            {
                string type = (item?.type ?? "").Trim().ToLowerInvariant();
                string text = OneLine(item?.text);
                if (!Types.Contains(type) || text.Length == 0 || text.Length > 300) continue;
                string[] files = (item.files ?? new string[0]).Select(f => MatchPath(f, paths)).Where(f => f != null).Distinct().ToArray();
                if (files.Length == 0) continue;
                valid.Add(new ChangeItem { type = type, text = text, files = files });
            }
            return valid.ToArray();
        }

        /// <summary>The commit's path the AI cited, also when it gave the file name only.</summary>
        private static string MatchPath(string cited, List<string> paths)
        {
            cited = (cited ?? "").Trim().Replace('\\', '/');
            if (cited.Length == 0) return null;
            return paths.FirstOrDefault(p => string.Equals(p, cited, StringComparison.OrdinalIgnoreCase)) ??
                   paths.FirstOrDefault(p => p.EndsWith("/" + cited, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Merges entries about the same thing. The AI says which entries each merged one comes from and which it
        /// dropped on purpose; an entry it says nothing about is kept as it is, so none is lost silently.
        /// </summary>
        private static async Task<List<ChangeItem>> MergeAsync(List<ChangeItem> items)
        {
            try
            {
                string list = string.Join("\n", items.Select((item, i) => $"{i + 1}. [{item.type}] {item.text}"));
                string answer = await Llm.CompleteAsync(MergePrompt, list);
                MergeReply reply = JsonUtility.FromJson<MergeReply>(Llm.JsonPart(answer) ?? "{}");
                var merged = new List<ChangeItem>();
                var accounted = new HashSet<int>((reply?.dropped ?? new int[0]).Where(i => i >= 1 && i <= items.Count));
                foreach (MergedItem item in reply?.items ?? new MergedItem[0])
                {
                    string type = (item?.type ?? "").Trim().ToLowerInvariant();
                    string text = OneLine(item?.text);
                    int[] from = item?.from ?? new int[0];
                    if (!Types.Contains(type) || text.Length == 0 || text.Length > 300 || from.Length == 0 || from.Any(i => i < 1 || i > items.Count)) continue;
                    merged.Add(new ChangeItem { type = type, text = text, files = from.SelectMany(i => items[i - 1].files ?? new string[0]).Distinct().ToArray() });
                    accounted.UnionWith(from);
                }
                if (merged.Count == 0) return items;
                merged.AddRange(items.Where((item, i) => !accounted.Contains(i + 1)));
                return merged;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Android Build Supporter] The changelog could not be shortened: " + e.Message);
                return items;
            }
        }

        /// <summary>The entry made from the commit message, when the AI writer is not used.</summary>
        private static ChangeItem[] FromMessage(GitCommit commit)
        {
            string subject = OneLine(commit.Subject);
            string type = FixWords.IsMatch(subject) ? "fixed" : AddWords.IsMatch(subject) ? "added" : "changed";
            subject = ConventionalPrefix.Replace(subject, "");
            if (subject.Length == 0) return new ChangeItem[0];
            return new[] { new ChangeItem { type = type, text = char.ToUpperInvariant(subject[0]) + subject.Substring(1) } };
        }

        /// <summary>Added, Fixed and Changed, each with its entries.</summary>
        /// <param name="notable">Whether a commit was more than a build commit, which gives a line even without entries.</param>
        private static string Format(List<ChangeItem> items, bool notable)
        {
            var text = new StringBuilder();
            for (int t = 0; t < Types.Length; t++)
            {
                List<string> lines = items.Where(i => i.type == Types[t]).Select(i => i.text).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (lines.Count == 0) continue;
                if (text.Length > 0) text.Append('\n');
                text.Append(Headings[t]).Append('\n');
                foreach (string line in lines) text.Append("- ").Append(line).Append('\n');
            }
            return text.Length > 0 ? text.ToString().TrimEnd() : notable ? NothingNotable : "";
        }

        private static bool IsCode(string path) =>
            CodeExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)) &&
            !path.EndsWith("packages-lock.json", StringComparison.OrdinalIgnoreCase);

        private static string Key(string hash) => hash.Substring(0, 10);

        private static string OneLine(string text) =>
            Regex.Replace(text ?? "", @"\s+", " ").Trim().TrimStart('-', '*', ' ');

        private static string Clip(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "\n… (cut)";

        private static bool cleaned;

        /// <summary>Once per session: removes the summaries of older prompts.</summary>
        private static void CleanOldCaches()
        {
            if (cleaned) return;
            cleaned = true;
            string parent = Path.GetDirectoryName(CacheFolder);
            if (parent == null || !Directory.Exists(parent)) return;
            foreach (string folder in Directory.GetDirectories(parent).Where(d => Path.GetFileName(d) != Path.GetFileName(CacheFolder)))
            {
                try
                {
                    Directory.Delete(folder, true);
                }
                catch (Exception)
                {
                    // In use or read-only: tried again next session.
                }
            }
        }

        private static CommitSummary LoadCache(string hash)
        {
            string path = Path.Combine(CacheFolder, hash + ".json");
            try
            {
                return File.Exists(path) ? JsonUtility.FromJson<CommitSummary>(File.ReadAllText(path)) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void SaveCache(CommitSummary summary)
        {
            Directory.CreateDirectory(CacheFolder);
            File.WriteAllText(Path.Combine(CacheFolder, summary.hash + ".json"), JsonUtility.ToJson(summary));
        }
    }
}
