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

    /// <summary>The changelog of a variant's next build, written by Preview and editable by hand.</summary>
    [Serializable]
    internal sealed class ChangelogDraft
    {
        public string text = "";
        /// <summary>What Preview wrote; the text differs from it once edited by hand.</summary>
        public string generated = "";
        /// <summary>Commit of the last build the draft starts after; empty when none was known.</summary>
        public string since = "";
        /// <summary>The commit the draft goes up to.</summary>
        public string head = "";

        public bool IsEmpty => string.IsNullOrWhiteSpace(text);
        public bool Edited => (text ?? "") != (generated ?? "");
    }

    /// <summary>
    /// Writes the changelog of the commits since a variant's last build. Each commit is summarised once from its
    /// diff by the AI writer and cached; entries citing files the commit did not change are dropped. Without the AI,
    /// or when it fails, a commit's message is used instead.
    /// </summary>
    internal static class Changelog
    {
        /// <summary>The version in the path drops summaries written by an older prompt.</summary>
        private const string CacheFolder = "Library/ThanhDV.AndroidBuildSupporter/Changelog/v1";
        public const int FirstCommits = 20;
        private const int MaxCommits = 100;
        private const int MaxFilesListed = 60;
        private const int MaxCodeFiles = 40;
        private const int MaxDiffChars = 8000;
        private const int MaxBatchChars = 40000;
        /// <summary>Longer lists are merged by the AI into a shorter one.</summary>
        private const int MergeAbove = 8;
        public const string NothingNotable = "Internal changes only.";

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
- Leave out refactoring, formatting, comments, logging, editor-only tools and tests. A commit may have no entry.
- Each entry is one short English sentence of at most 15 words, in plain words, without code identifiers unless a tester needs them. Do not start it with its type.
- type is ""added"", ""fixed"" or ""changed"".
- files lists the paths the entry is based on, copied exactly from that commit's file list.
- Never state anything the diff and the file list do not show.

Answer with JSON only, in this shape, with every commit you were given:
{""commits"":[{""hash"":""<hash as given>"",""items"":[{""type"":""fixed"",""text"":""..."",""files"":[""Assets/...""]}]}]}";

        private const string MergePrompt = @"You shorten the changelog of a Unity game build for its QA testers. You get numbered entries, oldest first, each with its type.

Rules:
- Merge entries about the same thing into one, and drop repeats.
- A feature added and later fixed or changed in the same list is one ""added"" entry.
- Keep every other change, and never add anything the entries do not say.
- Each entry is one short English sentence of at most 15 words.
- type is ""added"", ""fixed"" or ""changed""; from lists the numbers of the entries it comes from.

Answer with JSON only, in this shape:
{""items"":[{""type"":""added"",""text"":""..."",""from"":[1,3]}]}";

        [Serializable]
        private sealed class CommitSummary
        {
            public string hash;
            public ChangeItem[] items = new ChangeItem[0];
            /// <summary>Only build settings changed (the commit recording a build): not a change to report.</summary>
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
        }

        private sealed class Input
        {
            public GitCommit Commit;
            public List<(char status, string path)> Files;
            public string Text;
        }

        public static ChangelogDraft Draft(BuildVariant variant)
        {
            LocalSettings local = LocalSettings.instance;
            if (local.qaDraft == null) local.qaDraft = new ChangelogDraft();
            if (local.releaseDraft == null) local.releaseDraft = new ChangelogDraft();
            return variant == BuildVariant.QA ? local.qaDraft : local.releaseDraft;
        }

        /// <returns>The commit of the variant's last successful build, shared through the project settings; null when none.</returns>
        public static string LastBuilt(BuildVariant variant)
        {
            BuildSupporterSettings settings = BuildSupporterSettings.instance;
            string hash = variant == BuildVariant.QA ? settings.lastQaCommit : settings.lastReleaseCommit;
            return Git.IsHash(hash) ? hash : null;
        }

        private static string Name(BuildVariant variant) => variant == BuildVariant.QA ? "QA" : "release";

        /// <summary>Writes the variant's draft from the commits since its last build.</summary>
        /// <returns>What the draft covers, or what went wrong, and whether all went well.</returns>
        public static async Task<(string message, bool ok)> PreviewAsync(BuildVariant variant, Action<string> progress)
        {
            string head = await Git.HeadAsync();
            if (head == null) return ("This project is not a git repository with commits.", false);

            var (commits, since, rangeNote) = await CommitsAsync(LastBuilt(variant), head, Name(variant));
            var (text, note) = await WriteAsync(commits, progress);
            ChangelogDraft draft = Draft(variant);
            draft.text = draft.generated = text;
            draft.since = since ?? "";
            draft.head = head;
            LocalSettings.instance.Save();

            string message = commits.Count == 0 ? $"No new commits since the last {Name(variant)} build." :
                text.Length == 0 ? "These commits only change build settings." :
                $"Written from {commits.Count} commit(s).";
            string extra = string.Join(" ", new[] { rangeNote, note }.Where(n => n != null));
            return (extra.Length == 0 ? message : message + " " + extra, note == null);
        }

        /// <summary>
        /// The changelog a build of <paramref name="head"/> attaches: the variant's draft, brought up to that commit.
        /// A draft not edited by hand is written again; an edited one keeps its text and gets the newer commits below.
        /// </summary>
        /// <returns>Null when the changelog is off or the draft is empty.</returns>
        public static async Task<string> ForBuildAsync(BuildVariant variant, string head)
        {
            ChangelogDraft draft = Draft(variant);
            if (!LocalSettings.instance.changelogEnabled || draft.IsEmpty) return null;
            string text = draft.text.Trim();
            if (head == null || (draft.head == head && draft.since == (LastBuilt(variant) ?? ""))) return text;

            try
            {
                if (!draft.Edited)
                {
                    var (commits, _, _) = await CommitsAsync(LastBuilt(variant), head, Name(variant));
                    string fresh = (await WriteAsync(commits, null)).text;
                    return fresh.Length > 0 ? fresh : null;
                }

                if (!await Git.ExistsAsync(draft.head)) return text;
                List<GitCommit> newer = await Git.LogAsync(draft.head, head, MaxCommits);
                string added = (await WriteAsync(newer, null)).text;
                return added.Length == 0 || added == NothingNotable ? text : $"{text}\n\nAlso since {Git.Short(draft.head)}:\n{added}";
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Android Build Supporter] Could not bring the changelog up to date, so the draft is used as it is: " + e.Message);
                return text;
            }
        }

        /// <summary>After a successful build: the variant's next changelog starts after this commit, and its draft is used up.</summary>
        public static void OnBuilt(BuildVariant variant, string head)
        {
            if (head == null) return;
            BuildSupporterSettings settings = BuildSupporterSettings.instance;
            if (variant == BuildVariant.QA) settings.lastQaCommit = head;
            else settings.lastReleaseCommit = head;
            settings.Save();

            ChangelogDraft draft = Draft(variant);
            draft.text = draft.generated = draft.since = draft.head = "";
            LocalSettings.instance.Save();
        }

        /// <summary>The commits since <paramref name="since"/>, or the last <see cref="FirstCommits"/> when it is not known here.</summary>
        private static async Task<(List<GitCommit> commits, string since, string note)> CommitsAsync(string since, string head, string variant)
        {
            if (since != null && await Git.ExistsAsync(since))
            {
                List<GitCommit> commits = await Git.LogAsync(since, head, MaxCommits);
                return (commits, since, commits.Count == MaxCommits ? $"Only the newest {MaxCommits} commits are used." : null);
            }
            string note = since == null
                ? $"No {variant} build recorded yet, so the last {FirstCommits} commits are used."
                : $"Commit {Git.Short(since)} of the last {variant} build is not in this repository (pull first), so the last {FirstCommits} commits are used.";
            return (await Git.LogAsync(null, head, FirstCommits), null, note);
        }

        private static async Task<(string text, string note)> WriteAsync(List<GitCommit> commits, Action<string> progress)
        {
            var (items, notable, note) = await SummarizeAsync(commits, progress);
            if (items.Count > MergeAbove && Llm.IsConfigured)
            {
                progress?.Invoke("Shortening the changelog…");
                items = await MergeAsync(items);
            }
            return (Format(items, notable), note);
        }

        /// <returns>The entries of the commits, oldest first; whether any commit changed more than build settings; a note when the AI was not used.</returns>
        private static async Task<(List<ChangeItem> items, bool notable, string note)> SummarizeAsync(List<GitCommit> commits, Action<string> progress)
        {
            // Oldest first, so a feature comes before its later fix.
            commits = Enumerable.Reverse(commits).ToList();
            var results = new Dictionary<string, ChangeItem[]>();
            var pending = new List<Input>();
            bool notable = false;
            for (int i = 0; i < commits.Count; i++)
            {
                GitCommit commit = commits[i];
                CommitSummary cached = LoadCache(commit.Hash);
                if (cached != null)
                {
                    results[commit.Hash] = cached.items ?? new ChangeItem[0];
                    notable |= !cached.skipped;
                    continue;
                }

                progress?.Invoke($"Reading commit {i + 1} of {commits.Count}…");
                List<(char status, string path)> files = await Git.FilesAsync(commit.Hash);
                if (files.All(f => Git.BuildFiles.Contains(f.path)))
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
                note = "The AI writer is not set up, so the commit messages are listed.";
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
            return (commits.SelectMany(c => results[c.Hash]).ToList(), notable, note);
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

        /// <summary>Merges entries about the same thing; the merged ones must say which entries they come from.</summary>
        private static async Task<List<ChangeItem>> MergeAsync(List<ChangeItem> items)
        {
            try
            {
                string list = string.Join("\n", items.Select((item, i) => $"{i + 1}. [{item.type}] {item.text}"));
                string answer = await Llm.CompleteAsync(MergePrompt, list);
                MergeReply reply = JsonUtility.FromJson<MergeReply>(Llm.JsonPart(answer) ?? "{}");
                var merged = new List<ChangeItem>();
                foreach (MergedItem item in reply?.items ?? new MergedItem[0])
                {
                    string type = (item?.type ?? "").Trim().ToLowerInvariant();
                    string text = OneLine(item?.text);
                    int[] from = item?.from ?? new int[0];
                    if (!Types.Contains(type) || text.Length == 0 || text.Length > 300 || from.Length == 0 || from.Any(i => i < 1 || i > items.Count)) continue;
                    merged.Add(new ChangeItem { type = type, text = text, files = from.SelectMany(i => items[i - 1].files ?? new string[0]).Distinct().ToArray() });
                }
                return merged.Count > 0 ? merged : items;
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
        /// <param name="notable">Whether a commit changed more than build settings, which gives a line even without entries.</param>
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
