#if UNITY_6000_7_OR_NEWER
using System;
using UnityEngine.UIElements;

namespace Unity.Services.CloudCode.Authoring.Editor.Modules.UI
{
    static class SanitizedTextInput
    {
        // The caret has already moved past a typed invalid character, so it is put back where the user typed.
        internal static void SetValue(TextField field, string rawValue, Func<string, string> sanitize)
        {
            var sanitizedValue = sanitize(rawValue);
            if (sanitizedValue == rawValue)
                return;

            var cursorIndex = SanitizedIndex(rawValue, field.cursorIndex, sanitize);
            var selectIndex = SanitizedIndex(rawValue, field.selectIndex, sanitize);
            field.value = sanitizedValue;
            field.SelectRange(cursorIndex, selectIndex);
        }

        // The name sanitizers only remove, trim or truncate characters, so the text before an index keeps its order.
        internal static int SanitizedIndex(string rawValue, int index, Func<string, string> sanitize)
        {
            var clampedIndex = Math.Max(0, Math.Min(index, rawValue.Length));
            return sanitize(rawValue.Substring(0, clampedIndex)).Length;
        }
    }
}
#endif
