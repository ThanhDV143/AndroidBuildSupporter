using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;

namespace ThanhDV.AndroidBuildSupporter
{
    /// <summary>
    /// Opens when a build is pressed with Attach changelog on: commit what is left if wanted, read and edit the
    /// changelog written for this build, then build with it or without it.
    /// </summary>
    internal sealed class BuildReviewWindow : EditorWindow
    {
        private const int FilesShown = 12;

        /// <summary>
        /// The last review of each variant while HEAD stays the same, so Cancel, or a build stopped by its checks,
        /// keeps the edits and does not ask the AI again.
        /// </summary>
        private static readonly Dictionary<BuildVariant, (string head, ChangelogResult result, string text)> Kept =
            new Dictionary<BuildVariant, (string head, ChangelogResult result, string text)>();

        [SerializeField] private BuildVariant variant;

        private Form form;
        private string head;
        private bool loaded;
        private bool busy;
        /// <summary>Changed files to show, without .meta files and the build file.</summary>
        private List<string> uncommitted = new List<string>();
        private bool buildFileChanged;
        private string commitMessage = "";
        private ChangelogResult result;
        private string text = "";
        private string status;
        private string statusKind = "info";

        public static bool IsOpen => HasOpenInstances<BuildReviewWindow>();

        public static void Open(BuildVariant variant)
        {
            if (IsOpen)
            {
                GetWindow<BuildReviewWindow>().Focus();
                return;
            }
            var window = CreateInstance<BuildReviewWindow>();
            window.variant = variant;
            window.titleContent = new GUIContent(Title(variant));
            window.minSize = new Vector2(520, 520);
            window.ShowUtility();
        }

        private static string Title(BuildVariant variant) => variant == BuildVariant.Release ? "Build release" : "Build QA";

        private void CreateGUI()
        {
            VisualElement root = rootVisualElement;
            var style = AssetDatabase.LoadAssetAtPath<StyleSheet>(BuildSupporterWindow.StylePath);
            if (style != null) root.styleSheets.Add(style);
            root.AddToClassList("abs-root");
            form = new Form();

            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.AddToClassList("abs-scroll");
            root.Add(scroll);
            var page = new VisualElement();
            page.AddToClassList("abs-page");
            scroll.Add(page);
            BuildChangesCard(page);
            BuildChangelogCard(page);
            BuildFooter(root);

            form.Refresh();
            LoadAsync(false);
        }

        private void BuildChangesCard(VisualElement page)
        {
            VisualElement changes = Form.Card(page, "Uncommitted changes",
                "Commit them to have them in this build's changelog. Left uncommitted, they are built but not in the changelog.");
            form.Hint(changes, FileList);
            form.Hint(changes, () => buildFileChanged ? "ProjectSettings.asset has changes too: they go into the build's commit with the version code." : null);
            VisualElement messageRow = Form.Row(changes, "Message");
            TextField message = form.TextIn(messageRow, () => commitMessage, v => commitMessage = v);
            // Follows typing, so the Commit button is enabled as soon as there is a message.
            message.isDelayed = false;
            message.multiline = true;
            message.AddToClassList("abs-multiline-short");
            Button commit = Form.Button(messageRow, "Commit", CommitAsync, "Save open scenes and assets, then commit every change (git add -A) with this message");
            form.OnRefresh(() =>
            {
                changes.style.display = loaded && uncommitted.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;
                commit.SetEnabled(!busy && commitMessage.Trim().Length > 0);
            });
        }

        private void BuildChangelogCard(VisualElement page)
        {
            VisualElement changelog = Form.Card(page, "Changelog",
                "Edit it as needed: the build adds it to the Discord message, the history and its git tag.");
            form.Hint(changelog, () => result?.Source);
            VisualElement row = Form.Row(changelog, "Text");
            TextField field = form.TextIn(row, () => text, v =>
            {
                text = v;
                Keep();
            });
            field.isDelayed = false;
            field.multiline = true;
            field.AddToClassList("abs-multiline");
            Button regenerate = Form.Button(row, "Regenerate", () => WriteAsync(true), "Write it again, reading every commit again");
            form.OnRefresh(() =>
            {
                field.SetEnabled(!busy && result != null);
                regenerate.SetEnabled(!busy && head != null);
            });
            form.Notice(changelog, () => result?.Note, "warning");
            form.Notice(changelog, () => status, () => statusKind);
        }

        private void BuildFooter(VisualElement root)
        {
            var footer = new VisualElement();
            footer.AddToClassList("abs-footer");
            var buttons = new VisualElement();
            buttons.AddToClassList("abs-actions");
            // Closing the window cancels.
            var without = new Button(() => StartBuild(null)) { text = "Build without changelog", tooltip = "Build with no changelog in Discord, the history or the git tag" };
            var build = new Button(() => StartBuild(text.Trim())) { text = Title(variant), tooltip = "Build with this changelog" };
            without.AddToClassList("abs-action");
            build.AddToClassList("abs-action");
            build.AddToClassList("abs-action-primary");
            buttons.Add(without);
            buttons.Add(build);
            footer.Add(buttons);
            root.Add(footer);
            form.OnRefresh(() =>
            {
                without.SetEnabled(!busy && !BuildRunner.IsRunning);
                build.SetEnabled(!busy && result != null && !BuildRunner.IsRunning);
            });
        }

        /// <summary>Commits made in another Git client while the window is open show up when coming back to it.</summary>
        private void OnFocus()
        {
            if (loaded && !busy) LoadAsync(false, true);
        }

        private string FileList()
        {
            if (uncommitted.Count == 0) return null;
            string list = string.Join("\n", uncommitted.Take(FilesShown));
            return uncommitted.Count > FilesShown ? list + $"\n… and {uncommitted.Count - FilesShown} more" : list;
        }

        /// <summary>Reads git status and HEAD, then writes the changelog unless the last review of this HEAD is kept.</summary>
        /// <param name="quiet">Without the "Reading" notice, for the check made each time the window gets focus.</param>
        private async void LoadAsync(bool fresh, bool quiet = false)
        {
            busy = true;
            if (!quiet) SetStatus("Reading git status…", "info");
            var (changes, error) = await Git.StatusAsync();
            string current = error == null ? await Git.HeadAsync() : null;
            await VersionCode.LoadTaggedAsync();
            if (this == null) return;

            head = current;
            if (head == null)
            {
                busy = false;
                SetStatus(error ?? "This project is not a git repository with commits.", "error");
                return;
            }
            uncommitted = changes
                .Where(c => Git.PathOf(c) != Git.BuildFile && !Git.PathOf(c).EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                .ToList();
            buildFileChanged = changes.Any(c => Git.PathOf(c) == Git.BuildFile);
            loaded = true;
            string versionError = VersionCode.Evaluate(out int code);
            titleContent = new GUIContent(versionError == null ? $"{Title(variant)} {PlayerSettings.bundleVersion} ({code})" : Title(variant));

            if (!fresh && Kept.TryGetValue(variant, out var kept) && kept.head == head)
            {
                result = kept.result;
                text = kept.text;
                busy = false;
                SetStatus(quiet ? status : null, statusKind);
                return;
            }
            await WriteChangelogAsync(fresh);
        }

        private async void WriteAsync(bool fresh)
        {
            if (busy) return;
            await WriteChangelogAsync(fresh);
        }

        private async Task WriteChangelogAsync(bool fresh)
        {
            busy = true;
            SetStatus("Writing the changelog…", "info");
            try
            {
                ChangelogResult written = await Changelog.WriteAsync(variant, fresh, progress =>
                {
                    if (this != null) SetStatus(progress, "info");
                });
                if (this == null) return;
                result = written;
                text = written.Text;
                Keep();
                SetStatus(null, "info");
            }
            catch (Exception e)
            {
                if (this == null) return;
                // Still lets the changelog be typed by hand.
                result = new ChangelogResult { Text = "" };
                text = "";
                SetStatus("Could not write the changelog: " + e.Message, "error");
            }
            finally
            {
                if (this != null)
                {
                    busy = false;
                    form.Refresh();
                }
            }
        }

        private void Keep()
        {
            if (head != null && result != null) Kept[variant] = (head, result, text);
        }

        private async void CommitAsync()
        {
            if (busy) return;
            // Unsaved scenes and assets would be left out of the commit; Cancel stops here.
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            AssetDatabase.SaveAssets();

            busy = true;
            SetStatus("Committing…", "info");
            string error;
            try
            {
                error = await Git.CommitAllAsync(commitMessage.Trim());
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            if (this == null) return;
            busy = false;
            if (error != null)
            {
                SetStatus("Commit failed: " + error, "error");
                return;
            }
            commitMessage = "";
            // HEAD moved: the changelog is written again, reading only the new commit.
            LoadAsync(false);
        }

        private void StartBuild(string changelog)
        {
            if (busy) return;
            string note = changelog != null && uncommitted.Count > 0
                ? $"Built with {uncommitted.Count} uncommitted file(s), which this changelog does not cover."
                : null;
            Close();
            BuildRunner.Start(variant, string.IsNullOrEmpty(changelog) ? null : changelog, note);
        }

        private void SetStatus(string message, string kind)
        {
            status = message;
            statusKind = kind;
            form?.Refresh();
        }
    }
}
