using System;
using System.IO;
using System.Text;

namespace Athena.Updater;

/// <summary>
/// macOS .app layout awareness for the updater.
/// </summary>
internal static class MacAppBundle
{
    // create_app_bundle writes the release version into both of these.
    private static readonly string[] VersionKeys = ["CFBundleVersion", "CFBundleShortVersionString"];

    // Kept in sync with release.sh (create_app_bundle) and Scripts/stage-browser-runtime.py.
    // macOS TCC terminates the whole process (SIGABRT) when Chromium/CEF invokes a protected
    // framework API (such as IOBluetooth during WebAuthn/passkey discovery or WebRTC camera/mic)
    // without the matching usage description in the main bundle's Info.plist.
    internal static readonly (string Key, string Description)[] RequiredPrivacyUsageDescriptions =
    [
        ("NSBluetoothAlwaysUsageDescription",
            "Athena uses Bluetooth in its built-in browser for passkeys, security keys, and web pages that request Bluetooth device access."),
        ("NSBluetoothPeripheralUsageDescription",
            "Athena uses Bluetooth in its built-in browser for passkeys, security keys, and web pages that request Bluetooth device access."),
        ("NSCameraUsageDescription",
            "Athena uses the camera when a web page in the built-in browser requests camera access."),
        ("NSMicrophoneUsageDescription",
            "Athena uses the microphone when a web page in the built-in browser requests microphone access."),
        ("NSLocationUsageDescription",
            "Athena uses your location when a web page in the built-in browser requests location access."),
        ("NSLocalNetworkUsageDescription",
            "Athena accesses the local network when connecting to local services or when a web page in the built-in browser requests local network access.")
    ];

    /// <summary>
    /// Returns the enclosing <c>.app</c> directory when <paramref name="installDirectory"/>
    /// is a bundle's <c>Contents/MacOS</c>, or null for a flat install.
    /// </summary>
    public static string? ResolveBundleRoot(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return null;
        }

        // AppDomain.CurrentDomain.BaseDirectory — which is what the session's
        // InstallDirectory is built from — always carries a trailing separator, and
        // Path.GetFileName returns "" for a path that ends in one.
        var macOsDir = Path.GetFullPath(installDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(Path.GetFileName(macOsDir), "MacOS", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var contentsDir = Path.GetDirectoryName(macOsDir);
        if (contentsDir == null ||
            !string.Equals(Path.GetFileName(contentsDir), "Contents", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var bundleRoot = Path.GetDirectoryName(contentsDir);
        if (bundleRoot == null ||
            !Path.GetFileName(bundleRoot).EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // The name shape alone is a coincidence waiting to happen. Info.plist is what
        // actually makes a directory a bundle, so require it before moving anything.
        return File.Exists(Path.Combine(contentsDir, "Info.plist")) ? bundleRoot : null;
    }

    /// <summary>
    /// Writes <paramref name="version"/> into the bundle's <c>CFBundleVersion</c> and
    /// <c>CFBundleShortVersionString</c>. Returns false when there is nothing to do — a
    /// flat install, an unusable version, or a plist that already reads that version.
    /// </summary>
    /// <remarks>
    /// ApplyUpdate only writes inside Contents/MacOS, so without this the bundle keeps
    /// advertising whatever version its DMG shipped: Finder, Gatekeeper and anything else
    /// reading Info.plist see a version the app stopped being several updates ago.
    /// </remarks>
    public static bool TryUpdateBundleVersion(string installDirectory, string version)
    {
        var bundleRoot = ResolveBundleRoot(installDirectory);
        if (bundleRoot == null || !IsWritableVersion(version))
        {
            return false;
        }

        var plistPath = Path.Combine(bundleRoot, "Contents", "Info.plist");
        var original = File.ReadAllText(plistPath);
        var updated = original;
        ApplyVersionUpdate(ref updated, version);

        if (string.Equals(updated, original, StringComparison.Ordinal))
        {
            return false;
        }

        WritePlistAtomically(plistPath, updated);
        return true;
    }

    /// <summary>
    /// Ensures the bundle's <c>Info.plist</c> declares every macOS privacy usage description
    /// required by Athena and its embedded Chromium runtime, inserting only missing entries
    /// without altering existing keys, values, or the XML DOCTYPE.
    /// </summary>
    public static bool TryEnsurePrivacyUsageDescriptions(string installDirectory)
    {
        var bundleRoot = ResolveBundleRoot(installDirectory);
        if (bundleRoot == null)
        {
            return false;
        }

        var plistPath = Path.Combine(bundleRoot, "Contents", "Info.plist");
        var original = File.ReadAllText(plistPath);
        var updated = original;
        if (!TryInsertMissingPrivacyUsageDescriptions(ref updated) ||
            string.Equals(updated, original, StringComparison.Ordinal))
        {
            return false;
        }

        WritePlistAtomically(plistPath, updated);
        return true;
    }

    /// <summary>
    /// Updates both the bundle version (when <paramref name="version"/> is writable) and any
    /// missing macOS privacy usage descriptions in a single atomic <c>Info.plist</c> swap.
    /// </summary>
    public static bool TryUpdateBundleMetadata(string installDirectory, string? version)
    {
        var bundleRoot = ResolveBundleRoot(installDirectory);
        if (bundleRoot == null)
        {
            return false;
        }

        var plistPath = Path.Combine(bundleRoot, "Contents", "Info.plist");
        var original = File.ReadAllText(plistPath);
        var updated = original;
        if (!string.IsNullOrWhiteSpace(version) && IsWritableVersion(version))
        {
            ApplyVersionUpdate(ref updated, version);
        }

        TryInsertMissingPrivacyUsageDescriptions(ref updated);

        if (string.Equals(updated, original, StringComparison.Ordinal))
        {
            return false;
        }

        WritePlistAtomically(plistPath, updated);
        return true;
    }

    private static void ApplyVersionUpdate(ref string text, string version)
    {
        foreach (var key in VersionKeys)
        {
            TrySetPlistString(ref text, key, version);
        }
    }

    private static void WritePlistAtomically(string plistPath, string content)
    {
        // Write through a temp file: a half-written Info.plist is an app macOS refuses to
        // launch at all, which is far worse than stale metadata.
        var temp = plistPath + $".tmp-{Guid.NewGuid():N}";
        File.WriteAllText(temp, content);
        File.Move(temp, plistPath, true);
    }

    private static bool TryInsertMissingPrivacyUsageDescriptions(ref string text)
    {
        const string OpenDict = "<dict>";
        const string CloseDict = "</dict>";

        var openDictIndex = text.IndexOf(OpenDict, StringComparison.Ordinal);
        var closeDictIndex = text.LastIndexOf(CloseDict, StringComparison.Ordinal);
        if (openDictIndex < 0 || closeDictIndex <= openDictIndex)
        {
            return false;
        }

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var indent = DetectEntryIndent(text, openDictIndex + OpenDict.Length, closeDictIndex);
        var insertion = new StringBuilder();
        var missingCount = 0;

        foreach (var (key, description) in RequiredPrivacyUsageDescriptions)
        {
            var keyMarker = $"<key>{key}</key>";
            if (text.IndexOf(keyMarker, StringComparison.Ordinal) >= 0)
            {
                continue;
            }

            insertion.Append(indent).Append(keyMarker).Append(newline);
            insertion.Append(indent).Append("<string>").Append(description).Append("</string>").Append(newline);
            missingCount++;
        }

        if (missingCount == 0)
        {
            return false;
        }

        var closeLineStart = FindLineStart(text, closeDictIndex);
        if (closeLineStart > 0 && IsHorizontalWhitespace(text, closeLineStart, closeDictIndex))
        {
            text = string.Concat(text.AsSpan(0, closeLineStart), insertion.ToString(), text.AsSpan(closeLineStart));
        }
        else
        {
            text = string.Concat(text.AsSpan(0, closeDictIndex), newline, insertion.ToString(), text.AsSpan(closeDictIndex));
        }

        return true;
    }

    private static string DetectEntryIndent(string text, int searchStart, int searchEnd)
    {
        var keyIndex = text.IndexOf("<key>", searchStart, searchEnd - searchStart, StringComparison.Ordinal);
        if (keyIndex > 0)
        {
            var lineStart = FindLineStart(text, keyIndex);
            if (keyIndex > lineStart && IsHorizontalWhitespace(text, lineStart, keyIndex))
            {
                return text.Substring(lineStart, keyIndex - lineStart);
            }
        }

        return "\t";
    }

    private static int FindLineStart(string text, int index)
    {
        var cursor = index;
        while (cursor > 0 && text[cursor - 1] is not ('\n' or '\r'))
        {
            cursor--;
        }

        return cursor;
    }

    private static bool IsHorizontalWhitespace(string text, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (text[i] is not (' ' or '\t'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Replaces the text of the <c>&lt;string&gt;</c> that follows <c>&lt;key&gt;</c>
    /// <paramref name="key"/><c>&lt;/key&gt;</c>, leaving every other byte alone.
    /// </summary>
    /// <remarks>
    /// Deliberately not an XDocument round-trip. XmlWriter re-emits the plist DOCTYPE with
    /// an empty internal subset — <c>...PropertyList-1.0.dtd"[]&gt;</c> — and Apple's own
    /// parser rejects that outright ("unexpected character [ while parsing DTD"), so the
    /// tidier-looking version produces a bundle nothing on the system can read.
    /// </remarks>
    private static bool TrySetPlistString(ref string text, string key, string value)
    {
        var keyMarker = $"<key>{key}</key>";
        var keyIndex = text.IndexOf(keyMarker, StringComparison.Ordinal);
        if (keyIndex < 0)
        {
            return false;
        }

        var cursor = keyIndex + keyMarker.Length;
        while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
        {
            cursor++;
        }

        const string Open = "<string>";
        const string Close = "</string>";
        if (string.CompareOrdinal(text, cursor, Open, 0, Open.Length) != 0)
        {
            // The key holds something other than a string; rewriting it would change the
            // entry's type.
            return false;
        }

        var valueStart = cursor + Open.Length;
        var valueEnd = text.IndexOf(Close, valueStart, StringComparison.Ordinal);
        if (valueEnd < 0)
        {
            return false;
        }

        text = string.Concat(text.AsSpan(0, valueStart), value, text.AsSpan(valueEnd));
        return true;
    }

    /// <summary>
    /// Accepts only the shape a release version actually has. Anything else is rejected
    /// rather than escaped: a version needing XML escaping is bad input, not a value worth
    /// writing into a plist.
    /// </summary>
    private static bool IsWritableVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        foreach (var c in version)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
            {
                return false;
            }
        }

        return char.IsAsciiDigit(version[0]);
    }
}
