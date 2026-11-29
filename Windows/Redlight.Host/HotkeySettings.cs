using System.Text.Json;
using System.Runtime.Versioning;
using Redlight.Services;

namespace Redlight.Host;

internal sealed class HotkeySettings(string directory)
{
    private static JsonSerializerOptions Options => DesktopStatusResponse.ShortcutJsonOptions;

    private string PathName => Path.Combine(directory, "hotkeys.json");

    public string? Error { get; private set; }
    public IReadOnlyList<HotkeyBinding> Bindings { get; private set; } = [];

    public bool Load()
    {
        try
        {
            var file = new FileInfo(PathName);
            if (file.Exists)
            {
                using var stream = file.OpenRead();
                if (stream.Length > 64 * 1024)
                    throw new InvalidDataException("The shortcut settings file exceeds 64 KiB.");
                var bindings = JsonSerializer.Deserialize<HotkeyBinding[]>(stream, Options);
                Bindings = Validate(bindings ?? []);
            }
            Error = null;
            return true;
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            Error = "Redlight could not load the shortcut settings. " + error.Message;
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    public void Replace(JsonElement bindings, NativeDesktopServices services)
    {
        var list = bindings.Deserialize<HotkeyBinding[]>(Options) ??
            throw new ArgumentException("Provide an array of shortcut bindings.");
        Save(Validate(list, checkAssignments: true), services);
    }

    [SupportedOSPlatform("windows")]
    public void ReplaceOne(JsonElement command, NativeDesktopServices services)
    {
        var action = command.GetProperty("action").Deserialize<DesktopAction>(Options);
        ValidateAction(action);
        var list = Bindings.Where(binding => binding.Action != action).ToList();
        if (command.TryGetProperty("virtualKey", out var key) && key.ValueKind != JsonValueKind.Null)
        {
            var binding = command.Deserialize<HotkeyBinding>(Options) ??
                throw new ArgumentException("Provide a shortcut with an action, modifiers and a virtual key.");
            if (!Bindings.Contains(binding))
                ValidateAssignment(binding);
            list.RemoveAll(other => other.Modifiers == binding.Modifiers && other.VirtualKey == binding.VirtualKey);
            list.Add(binding);
        }
        Save(Validate(list), services);
    }

    [SupportedOSPlatform("windows")]
    public void UseSuggested(NativeDesktopServices services)
    {
        foreach (var binding in HotkeyBinding.Suggested)
            ValidateAssignment(binding);
        var bindings = Bindings.Where(binding => !HotkeyBinding.Suggested.Any(suggested =>
            suggested.Action == binding.Action ||
            (suggested.Modifiers, suggested.VirtualKey) == (binding.Modifiers, binding.VirtualKey)));
        Save(Validate(bindings.Concat(HotkeyBinding.Suggested).ToArray()), services);
    }

    [SupportedOSPlatform("windows")]
    private void Save(IReadOnlyList<HotkeyBinding> list, NativeDesktopServices services)
    {
        Directory.CreateDirectory(directory);
        string temporary = PathName + ".new";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(list, Options));
            File.Move(temporary, PathName, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Error = "Redlight could not save the shortcut settings. " + error.Message;
            throw;
        }
        Bindings = list;
        Register(services);
    }

    [SupportedOSPlatform("windows")]
    public void Register(NativeDesktopServices services)
    {
        Error = null;
        try
        {
            services.ConfigureHotkeys(Bindings);
        }
        catch (TimeoutException error)
        {
            Error = "Windows did not acknowledge the shortcut registrations. " + error.Message;
        }
    }

    private HotkeyBinding[] Validate(IReadOnlyList<HotkeyBinding> list, bool checkAssignments = false)
    {
        if (list.Count > Enum.GetValues<DesktopAction>().Length)
            throw new ArgumentException("There are too many shortcut bindings.");
        foreach (var binding in list)
        {
            if (binding is null)
                throw new ArgumentException("A shortcut binding cannot be null.");
            ValidateAction(binding.Action);
            if (checkAssignments && !Bindings.Contains(binding))
                ValidateAssignment(binding);
            if ((uint)binding.Modifiers > 15 || (binding.Modifiers == 0 && binding.VirtualKey is not (>= 0x7c and <= 0x82)) || binding.VirtualKey is 0 or > 254)
                throw new ArgumentException("A shortcut must include a modifier and a valid virtual key.");
        }
        if (list.Select(binding => binding.Action).Distinct().Count() != list.Count)
            throw new ArgumentException("Give each shortcut action only one binding.");
        if (checkAssignments && list.Select(binding => (binding.Modifiers, binding.VirtualKey)).Distinct().Count() != list.Count)
            throw new ArgumentException("Give each key combination only one action.");
        return list.ToArray();
    }

    private static void ValidateAssignment(HotkeyBinding binding)
    {
        if (binding.ValidationError() is { } error)
            throw new ArgumentException(error);
    }

    private static void ValidateAction(DesktopAction action)
    {
        if (!Enum.IsDefined(action) || action is DesktopAction.Open or DesktopAction.Settings or DesktopAction.Quit or DesktopAction.TrayToggle)
            throw new ArgumentException("That action does not support a keyboard shortcut.");
    }
}
