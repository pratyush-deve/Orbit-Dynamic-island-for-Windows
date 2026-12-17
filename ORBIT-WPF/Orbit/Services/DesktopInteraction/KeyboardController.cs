using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.DesktopInteraction;

public sealed class KeyboardController
{
    private static readonly Dictionary<string, ushort> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11,
        ["alt"] = 0x12, ["menu"] = 0x12,
        ["shift"] = 0x10,
        ["win"] = 0x5B, ["lwin"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D,
        ["tab"] = 0x09,
        ["escape"] = 0x1B, ["esc"] = 0x1B,
        ["space"] = 0x20,
        ["backspace"] = 0x08, ["back"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E,
        ["insert"] = 0x2D,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pageup"] = 0x21, ["pgup"] = 0x21,
        ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["left"] = 0x25,
        ["up"] = 0x26,
        ["right"] = 0x27,
        ["down"] = 0x28,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B
    };

    static KeyboardController()
    {
        for (char c = 'A'; c <= 'Z'; c++) KeyMap[c.ToString()] = c;
        for (char c = '0'; c <= '9'; c++) KeyMap[c.ToString()] = c;
    }

    private readonly IInputSimulator _simulator;
    private readonly DesktopInteractionOptions _options;

    public KeyboardController(IInputSimulator simulator, DesktopInteractionOptions? options = null)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _options = options ?? new DesktopInteractionOptions();
    }

    public static bool TryResolveKey(string keyName, out ushort virtualKey)
    {
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(keyName)) return false;
        return KeyMap.TryGetValue(keyName.Trim(), out virtualKey);
    }

    public async Task<DesktopActionResult> ExecuteShortcutAsync(string actionId, IReadOnlyList<string> keys, CancellationToken ct)
    {
        if (keys == null || keys.Count == 0 || keys.Count > 4)
        {
            return new DesktopActionResult(actionId, false, "Input", "Shortcut must contain 1 to 4 valid keys.", "INVALID_ARGS");
        }

        var vks = new List<ushort>(keys.Count);
        foreach (string k in keys)
        {
            if (!TryResolveKey(k, out ushort vk))
            {
                return new DesktopActionResult(actionId, false, "Input", $"Unsupported key '{k}'.", "UNSUPPORTED_KEY");
            }
            vks.Add(vk);
        }

        var pressed = new List<ushort>(vks.Count);
        try
        {
            foreach (ushort vk in vks)
            {
                ct.ThrowIfCancellationRequested();
                if (!_simulator.KeyDown(vk))
                {
                    return new DesktopActionResult(actionId, false, "Input", "Keyboard input blocked by Windows.", "INPUT_BLOCKED");
                }
                pressed.Add(vk);
                await Task.Delay(15, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            for (int i = pressed.Count - 1; i >= 0; i--)
            {
                try { _simulator.KeyUp(pressed[i]); } catch { }
            }
        }

        return new DesktopActionResult(actionId, true, "Input", $"Executed shortcut ({string.Join("+", keys)}).");
    }

    public async Task<DesktopActionResult> TypeTextAsync(string actionId, string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new DesktopActionResult(actionId, false, "Input", "Text cannot be empty.", "INVALID_ARGS");
        }

        if (text.Length > _options.MaxTextLength)
        {
            return new DesktopActionResult(actionId, false, "Input", $"Text exceeds maximum length of {_options.MaxTextLength} characters.", "TEXT_TOO_LONG");
        }

        try
        {
            foreach (char ch in text)
            {
                ct.ThrowIfCancellationRequested();
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    _simulator.KeyDown(0x0D);
                    _simulator.KeyUp(0x0D);
                }
                else if (!_simulator.TypeUnicodeChar(ch))
                {
                    return new DesktopActionResult(actionId, false, "Input", "Unicode text input blocked by Windows.", "INPUT_BLOCKED");
                }

                if (_options.TypingDelayMs > 0)
                {
                    await Task.Delay(_options.TypingDelayMs, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // Never leave modifiers stuck if cancelled mid-typing
            _simulator.ReleaseAllHeldInputs();
        }

        // Never log typed text content for privacy
        return new DesktopActionResult(actionId, true, "Input", $"Entered {text.Length} character(s).");
    }
}
