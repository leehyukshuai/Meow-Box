using System.ComponentModel;
using Microsoft.UI.Xaml;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Controller.ViewModels;

public sealed class MappingDefinitionViewModel : ObservableObject
{
    private readonly ActionDefinitionViewModel _action;
    private bool _enabled;
    private string _keyId;
    private string _keyDisplayName = ResourceStringService.GetString("Mapping.SelectKey", "Select key");

    public MappingDefinitionViewModel(KeyActionMappingConfiguration model)
    {
        Id = string.IsNullOrWhiteSpace(model.Id) ? Guid.NewGuid().ToString("N") : model.Id;
        _enabled = model.Enabled;
        _keyId = model.KeyId ?? string.Empty;
        _action = new ActionDefinitionViewModel(model.Action);
        _action.PropertyChanged += OnActionChanged;
    }

    public string Id { get; }

    public string KeyId
    {
        get => _keyId;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (SetProperty(ref _keyId, normalizedValue))
            {
                OnPropertyChanged(nameof(KeyDescription));
            }
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (SetProperty(ref _enabled, value))
            {
                OnPropertyChanged(nameof(Summary));
                OnPropertyChanged(nameof(ListItemOpacity));
                OnPropertyChanged(nameof(DetailCardOpacity));
                OnPropertyChanged(nameof(EnabledHintText));
            }
        }
    }

    public ActionDefinitionViewModel Action => _action;

    public string KeyDisplayName
    {
        get => _keyDisplayName;
        private set
        {
            if (SetProperty(ref _keyDisplayName, value))
            {
                OnPropertyChanged(nameof(ListTitle));
            }
        }
    }

    public string ListTitle => KeyDisplayName;

    public string KeyDescription => HardwareKeyCatalog.GetDescription(KeyId);

    public string Summary => BuildSummary();

    public double ListItemOpacity => Enabled ? 1.0 : 0.52;

    public double DetailCardOpacity => Enabled ? 1.0 : 0.62;

    public string EnabledHintText => Enabled
        ? ResourceStringService.GetString("Mapping.EnabledHint.Active", "Custom action runs when this key is pressed.")
        : ResourceStringService.GetString("Mapping.EnabledHint.Disabled", "Remapping is disabled; pressing this key will not trigger a custom action.");

    public string ActionIconGlyph => MappingDisplayCatalog.GetIconGlyph(Action.Type);

    public void UpdateDisplay(string keyDisplayName)
    {
        KeyDisplayName = keyDisplayName;
    }

    public KeyActionMappingConfiguration ToConfiguration()
    {
        return new KeyActionMappingConfiguration
        {
            Id = Id,
            Name = KeyDisplayName,
            Enabled = Enabled,
            KeyId = KeyId,
            Action = Action.ToConfiguration()
        };
    }

    private string BuildSummary()
    {
        if (!Enabled)
        {
            return ResourceStringService.GetString("Mapping.Summary.DisabledShort", "Disabled");
        }

        if (!Action.HasAssignedAction)
        {
            return ActionCatalog.NoActionLabel;
        }

        if (string.Equals(Action.Type, HotkeyActionType.OpenApplication, StringComparison.OrdinalIgnoreCase))
        {
            return Action.HasTarget
                ? string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    ResourceStringService.GetString("Mapping.Summary.OpenAppFormat", "Open {0}"),
                    Action.TargetDisplayName)
                : ActionCatalog.GetLabel(HotkeyActionType.OpenApplication);
        }

        if (string.Equals(Action.Type, HotkeyActionType.SendStandardKey, StringComparison.OrdinalIgnoreCase))
        {
            var chordText = Action.KeyChordDisplayText;
            return !string.IsNullOrWhiteSpace(chordText)
                ? chordText
                : ActionCatalog.GetLabel(HotkeyActionType.SendStandardKey);
        }

        return Action.ActionLabel;
    }

    private void OnActionChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ActionIconGlyph));
    }
}
