using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;

namespace ThanhDV.AndroidBuildSupporter
{
    /// <summary>
    /// Bundle Version Code made from the version: the first part as is, every later part in 2 digits, then a 2-digit
    /// build number. 1.11 build 3 is 11103 and 1.2.3 build 0 is 1020300. With the same number of parts and every later
    /// part in 0–99, a higher version always gives a higher code.
    /// </summary>
    internal static class VersionCode
    {
        public const int MaxBuild = 99;
        /// <summary>The highest version code Google Play accepts.</summary>
        public const int MaxCode = 2100000000;
        public const int MinParts = 1;
        public const int MaxParts = 3;

        public static int BuildOf(int code) => code % 100;

        /// <summary>The code without its build number, or an error that says what is wrong with the version.</summary>
        public static bool TryGetBase(string version, int parts, out int baseCode, out string error)
        {
            baseCode = 0;
            error = null;
            string[] tokens = (version ?? "").Trim().Split('.');
            if (tokens.Length != parts)
            {
                error = $"Version must have {parts} part{(parts == 1 ? "" : "s")} ({Example(parts)}).";
                return false;
            }

            long value = 0;
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i];
                if (token.Length == 0 || !IsDigits(token))
                {
                    error = $"'{token}' is not a number.";
                    return false;
                }
                if (token.Length > 1 && token[0] == '0')
                {
                    error = $"'{token}' has a leading zero: {token.TrimStart('0').PadLeft(1, '0')} and {token} would give the same code.";
                    return false;
                }
                if (token.Length > 9)
                {
                    error = $"'{token}' is too large.";
                    return false;
                }

                int part = int.Parse(token);
                if (i > 0 && part > 99)
                {
                    error = $"'{token}' is above 99: every part after the first must be 0–99.";
                    return false;
                }
                value = i == 0 ? part : value * 100 + part;
            }

            if (value * 100 + MaxBuild > MaxCode)
            {
                error = $"Version is too large: version codes must stay at or below {MaxCode}.";
                return false;
            }
            baseCode = (int)value;
            return true;
        }

        public const int DefaultParts = 3;

        public static int Parts
        {
            get
            {
                int parts = BuildSupporterSettings.instance.versionParts;
                return parts >= MinParts && parts <= MaxParts ? parts : DefaultParts;
            }
        }

        /// <summary>
        /// The highest code of the builds tagged in git (0 when none), read by <see cref="LoadTaggedAsync"/>; null
        /// outside a git repository.
        /// </summary>
        public static int? LastTagged { get; private set; }

        public static async Task LoadTaggedAsync()
        {
            HashSet<int> codes = await Git.HeadAsync() == null ? null : await Git.TaggedCodesAsync();
            LastTagged = codes == null ? (int?)null : codes.DefaultIfEmpty(0).Max();
        }

        /// <summary>The code of the build running, which Player Settings holds until it ends.</summary>
        private static int? building;
        private static int restoreCode;

        /// <summary>
        /// The version code the next build uses, without writing anything.
        /// In a git repository: the highest of the code after the last tagged build, the version's build 00 and the
        /// code after Player Settings' one, which only serves as a floor for projects built before their first tag.
        /// A code without a tag (a failed build) is free again.
        /// Outside one: Player Settings' code while it belongs to the version, otherwise the version's build 00.
        /// </summary>
        /// <returns>Null when that code is valid, otherwise why it is not.</returns>
        public static string Evaluate(out int next)
        {
            int current = PlayerSettings.Android.bundleVersionCode;
            next = building ?? current;
            if (building != null) return null;
            if (!TryGetBase(PlayerSettings.bundleVersion, Parts, out int baseCode, out string error)) return error;

            if (LastTagged != null)
            {
                int tagged = LastTagged.Value + 1;
                next = Math.Max(Math.Max(tagged, baseCode * 100), current + 1);
                if (next / 100 == baseCode) return null;
                string reason = next == tagged ? $"the last tagged build is {LastTagged}" : $"Player Settings has {current}";
                return $"Version {PlayerSettings.bundleVersion} only has codes {baseCode * 100}–{baseCode * 100 + MaxBuild}, but {reason}. Raise the version.";
            }

            if (current / 100 == baseCode) return null;
            int code = baseCode * 100;
            if (code <= current)
                return $"Version {PlayerSettings.bundleVersion} gives version code {code}, which is not above the current {current}. " +
                       "Google Play rejects a lower code: raise the version, or set Bundle Version Code in Project Settings yourself.";
            next = code;
            return null;
        }

        /// <summary>The code of the build running, or the one the next build uses.</summary>
        public static int Next
        {
            get
            {
                Evaluate(out int next);
                return next;
            }
        }

        /// <summary>
        /// Writes the code <see cref="Evaluate"/> gives into Player Settings for the build that starts, until
        /// <see cref="EndBuild"/>. Only called when a build starts, so changing the version without building never moves it.
        /// </summary>
        public static string Apply()
        {
            string error = Evaluate(out int next);
            if (error != null || building != null) return error;
            restoreCode = PlayerSettings.Android.bundleVersionCode;
            PlayerSettings.Android.bundleVersionCode = next;
            building = next;
            return null;
        }

        /// <summary>
        /// In a git repository the build's tag holds its code, so Player Settings gets its own code back and the
        /// working tree stays as it was. Outside one, the code stays for a failed build to use again; a successful
        /// one stores the next code itself.
        /// </summary>
        public static void EndBuild()
        {
            if (building == null) return;
            building = null;
            if (LastTagged == null) return;
            PlayerSettings.Android.bundleVersionCode = restoreCode;
            AssetDatabase.SaveAssets();
        }

        private static bool IsDigits(string s)
        {
            foreach (char c in s)
                if (c < '0' || c > '9') return false;
            return true;
        }

        private static string Example(int parts) => parts == 1 ? "12" : parts == 2 ? "1.11" : "1.2.3";
    }
}
