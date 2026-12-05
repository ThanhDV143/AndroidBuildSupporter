using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
using UnityEngine.UIElements;

namespace ThanhDV.AndroidBuildSupporter
{
    /// <summary>The Changelog tab: the AI writer's API. The changelog itself is reviewed when a build starts.</summary>
    internal sealed class ChangelogPage
    {
        private Form form;
        private EditorWindow window;
        private bool busy;
        private string testResult;
        private string testKind = "info";

        public void Build(VisualElement page, Form form, EditorWindow window)
        {
            this.form = form;
            this.window = window;
            BuildWriterCard(page);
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
            // Last: Test checks the URL, model and key together.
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
    }
}
