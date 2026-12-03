using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEditor.SceneManagement;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace ThanhDV.AndroidBuildSupporter
{
    /// <summary>
    /// The Changelog tab: the AI writer's API, a quick commit of every change, and the draft of each variant's next
    /// changelog, written by Preview and editable by hand.
    /// </summary>
    internal sealed class ChangelogPage
    {
        private const int FilesShown = 12;
        private static readonly List<string> Variants = new List<string> { "QA", "Release" };

        private Form form;
        private EditorWindow window;
        private bool loaded;
        private string gitError;
        private string head;
        private List<string> changes = new List<string>();
        private bool busy;
        private BuildVariant variant = BuildVariant.QA;

        private string commitMessage = "";
        private string commitResult;
        private string commitKind = "info";
        private string testResult;
        private string testKind = "info";
        private string previewResult;
        private string previewKind = "info";

        private bool GitReady => loaded && gitError == null;

        public void Build(VisualElement page, Form form, EditorWindow window)
        {
            this.form = form;
            this.window = window;
            BuildWriterCard(page);
            BuildCommitCard(page);
            BuildChangelogCard(page);
            Reload();
        }

        /// <summary>Reads git status and HEAD again, for example when the window gets focus or a build ends.</summary>
        public async void Reload()
        {
            if (form == null) return;
            var (found, error) = await Git.StatusAsync();
            string current = error == null ? await Git.HeadAsync() : null;
            changes = found;
            gitError = error == null ? null : error.Contains("not a git repository") ? "This project is not in a git repository." : error;
            head = current;
            loaded = true;
            form.Refresh();
        }

        private void BuildWriterCard(VisualElement page)
        {
            BuildSupporterSettings settings = BuildSupporterSettings.instance;
            LocalSettings local = LocalSettings.instance;

            VisualElement writer = Form.Card(page, "AI writer",
                "Any OpenAI-compatible chat completions API. It reads the code diff of each commit, so vague commit messages still give a useful changelog. Without it, the changelog lists the commit messages.");
            form.Text(writer, "Base URL", () => settings.llmBaseUrl, v => SaveSetting(() => settings.llmBaseUrl = v.Trim()), Source.Tool)
                .tooltip = "For example https://api.example.com/v1";
            TextField model = form.Text(writer, "Model", () => settings.llmModel, v => SaveSetting(() => settings.llmModel = v.Trim()), Source.Tool);
            Button choose = null;
            choose = Form.Button(model.parent, "Choose", () => ChooseModelAsync(choose), "List the models of this API and pick one");
            form.OnRefresh(() => choose.SetEnabled(!busy && Llm.Endpoint != null && Llm.ApiKey.Length > 0));
            TextField key = form.Text(writer, "API key", () => local.llmApiKey, v =>
            {
                local.llmApiKey = v.Trim();
                local.Save();
                testResult = null;
            }, Source.Local, true);
            Button test = Form.Button(key.parent, "Test", TestAsync, "Send a short request to check the URL, model and key");
            form.OnRefresh(() => test.SetEnabled(!busy && Llm.IsConfigured));
            form.Hint(writer, () => Llm.KeyFromEnvironment
                ? $"The key comes from the {Llm.KeyVariable} environment variable."
                : $"On a build machine, the {Llm.KeyVariable} environment variable can hold the key instead.");
            form.Notice(writer, () => !string.IsNullOrWhiteSpace(settings.llmBaseUrl) && Llm.Endpoint == null
                ? "The base URL must start with https:// (http:// only for localhost)." : null, "error");
            form.Notice(writer, () => testResult, () => testKind, autoHide: true);
        }

        private void BuildCommitCard(VisualElement page)
        {
            VisualElement commit = Form.Card(page, "Commit", "Saves open scenes and assets, then commits every change (git add -A). Use your Git client for anything more.");
            VisualElement changesRow = Form.Row(commit, "Changes");
            Value(changesRow, () => !loaded ? "Reading…" : gitError ?? (changes.Count == 0 ? "Nothing to commit" : ShownChanges().Count == 0 ? "Only .meta files changed" : $"{ShownChanges().Count} changed file(s)"));
            Form.Button(changesRow, "Refresh", Reload, "Read git status again");
            form.Hint(commit, FileList);

            VisualElement messageRow = Form.Row(commit, "Message");
            TextField message = form.TextIn(messageRow, () => commitMessage, v => commitMessage = v);
            // Follows typing, so the Commit button is enabled as soon as there is a message.
            message.isDelayed = false;
            message.multiline = true;
            message.AddToClassList("abs-multiline-short");
            Button commitButton = Form.Button(messageRow, "Commit", CommitAsync, "Commit every change with this message");
            form.OnRefresh(() => commitButton.SetEnabled(!busy && GitReady && changes.Count > 0 && commitMessage.Trim().Length > 0 && !BuildRunner.IsRunning));
            form.Notice(commit, () => commitResult, () => commitKind, autoHide: true);
        }

        private void BuildChangelogCard(VisualElement page)
        {
            LocalSettings local = LocalSettings.instance;

            VisualElement changelog = Form.Card(page, "Changelog",
                "Each variant has a draft covering the commits since its last build. Preview writes it in English; edit it freely. " +
                "With Attach changelog on (above the build buttons), a successful build adds the draft of its variant to the Discord message and the history, then clears it.");

            VisualElement variantRow = Form.Row(changelog, "Variant");
            var variantField = new PopupField<string>(Variants, 0);
            variantField.AddToClassList("abs-control");
            variantField.RegisterValueChangedCallback(e =>
            {
                variant = e.newValue == "QA" ? BuildVariant.QA : BuildVariant.Release;
                previewResult = null;
                form.Refresh();
            });
            variantRow.Add(variantField);
            Button preview = Form.Button(variantRow, "Preview", PreviewAsync, "Write the draft from the commits since the last build of this variant");
            Button clear = Form.Button(variantRow, "Clear", () =>
            {
                ChangelogDraft draft = Changelog.Draft(variant);
                draft.text = draft.generated = draft.since = draft.head = "";
                local.Save();
                form.Refresh();
            }, "Empty the draft: the build attaches no changelog");
            form.OnRefresh(() =>
            {
                preview.SetEnabled(!busy && head != null && !BuildRunner.IsRunning);
                clear.SetEnabled(!busy && !Changelog.Draft(variant).IsEmpty);
            });

            VisualElement lastRow = Form.Row(changelog, "Last build", Source.Tool);
            Value(lastRow, () =>
            {
                string last = Changelog.LastBuilt(variant);
                return last == null ? "None recorded" : $"{Git.Short(last)}{(last == head ? " (HEAD)" : "")}";
            });

            VisualElement draftRow = Form.Row(changelog, "Draft", Source.Local);
            TextField text = form.TextIn(draftRow, () => Changelog.Draft(variant).text, v =>
            {
                Changelog.Draft(variant).text = v;
                local.Save();
            });
            text.multiline = true;
            text.AddToClassList("abs-multiline");
            form.Hint(changelog, DraftState);
            form.Notice(changelog, () => previewResult, () => previewKind, autoHide: true);
            form.Notice(changelog, () => loaded && gitError == null && head == null ? "The repository has no commit yet." : null, "info");
        }

        private string FileList()
        {
            if (!GitReady) return null;
            List<string> shown = ShownChanges();
            if (shown.Count == 0) return null;
            string list = string.Join("\n", shown.Take(FilesShown));
            return shown.Count > FilesShown ? list + $"\n… and {shown.Count - FilesShown} more" : list;
        }

        /// <summary>The changes without .meta files, which are still committed but rarely worth reading.</summary>
        private List<string> ShownChanges() =>
            changes.Where(c => !c.TrimEnd('"').EndsWith(".meta", StringComparison.OrdinalIgnoreCase)).ToList();

        private string DraftState()
        {
            if (!LocalSettings.instance.changelogEnabled) return "Attach changelog is off (above the build buttons): builds carry no changelog.";
            ChangelogDraft draft = Changelog.Draft(variant);
            if (draft.IsEmpty) return "Empty: press Preview. A build attaches no changelog while the draft is empty.";
            if (string.IsNullOrEmpty(draft.head)) return "Written by hand: the build attaches it as it is.";

            string state = $"Covers up to {Git.Short(draft.head)}" + (draft.Edited ? ", edited by hand." : ".");
            bool outdated = head != null && (draft.head != head || draft.since != (Changelog.LastBuilt(variant) ?? ""));
            if (!outdated) return state;
            return state + (draft.Edited
                ? " There are newer commits: the build adds them below your text."
                : " There are newer commits: the build writes it again.");
        }

        private Label Value(VisualElement row, Func<string> get)
        {
            var label = new Label();
            label.AddToClassList("abs-info");
            form.OnRefresh(() => label.text = get() ?? "");
            row.Add(label);
            return label;
        }

        private static void SaveSetting(Action change)
        {
            change();
            BuildSupporterSettings.instance.Save();
        }

        private async void TestAsync()
        {
            if (busy) return;
            busy = true;
            testResult = "Testing…";
            testKind = "info";
            form.Refresh();
            string error = await Llm.TestAsync();
            busy = false;
            testResult = error ?? "The AI writer answered.";
            testKind = error == null ? "ok" : "error";
            form.Refresh();
        }

        /// <summary>Lists the API's models under the button; picking one fills the Model field, which can still be typed in.</summary>
        private async void ChooseModelAsync(VisualElement anchor)
        {
            if (busy) return;
            busy = true;
            testResult = "Listing the models…";
            testKind = "info";
            form.Refresh();
            var (models, error) = await Llm.ModelsAsync();
            busy = false;
            testResult = error;
            testKind = "warning";
            form.Refresh();
            if (models == null) return;

            var dropdown = new ModelDropdown(models, id =>
            {
                SaveSetting(() => BuildSupporterSettings.instance.llmModel = id);
                testResult = null;
                form.Refresh();
            });
            // Shown after an await, outside the click's GUI event: Show adds the offset of whichever view drew last,
            // so that offset is taken off a position worked out on screen.
            Vector2 screen = window.position.position + anchor.worldBound.position;
            Vector2 offset = GUIUtility.GUIToScreenPoint(Vector2.zero);
            dropdown.Show(new Rect(screen - offset, anchor.worldBound.size));
        }

        /// <summary>The models in a drop-down with a search field, as there can be hundreds.</summary>
        private sealed class ModelDropdown : AdvancedDropdown
        {
            private readonly List<string> models;
            private readonly Action<string> select;

            public ModelDropdown(List<string> models, Action<string> select) : base(new AdvancedDropdownState())
            {
                this.models = models;
                this.select = select;
                minimumSize = new Vector2(320, 360);
            }

            protected override AdvancedDropdownItem BuildRoot()
            {
                var root = new AdvancedDropdownItem("Models");
                foreach (string id in models) root.AddChild(new AdvancedDropdownItem(id));
                return root;
            }

            protected override void ItemSelected(AdvancedDropdownItem item) => select(item.name);
        }

        private async void CommitAsync()
        {
            if (busy) return;
            // Unsaved scenes and assets would be left out of the commit; Cancel stops here.
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            AssetDatabase.SaveAssets();

            busy = true;
            commitResult = "Committing…";
            commitKind = "info";
            form.Refresh();
            try
            {
                string error = await Git.CommitAllAsync(commitMessage.Trim());
                if (error == null)
                {
                    commitMessage = "";
                    commitResult = $"Committed {Git.Short(await Git.HeadAsync())}.";
                    commitKind = "ok";
                }
                else
                {
                    commitResult = "Commit failed: " + error;
                    commitKind = "error";
                }
            }
            catch (Exception e)
            {
                commitResult = "Commit failed: " + e.Message;
                commitKind = "error";
            }
            finally
            {
                busy = false;
                Reload();
            }
        }

        private async void PreviewAsync()
        {
            if (busy) return;
            BuildVariant target = variant;
            ChangelogDraft draft = Changelog.Draft(target);
            if (draft.Edited && !draft.IsEmpty &&
                !EditorUtility.DisplayDialog("Preview changelog", "Replace the draft you edited by hand?", "Replace", "Cancel")) return;

            busy = true;
            SetPreview("Writing the changelog…", "info");
            try
            {
                var (message, ok) = await Changelog.PreviewAsync(target, progress => SetPreview(progress, "info"));
                SetPreview(message, ok ? "ok" : "warning");
            }
            catch (Exception e)
            {
                SetPreview("Preview failed: " + e.Message, "error");
            }
            finally
            {
                busy = false;
                Reload();
            }
        }

        private void SetPreview(string message, string kind)
        {
            previewResult = message;
            previewKind = kind;
            form.Refresh();
        }
    }
}
