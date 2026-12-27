namespace SiloPlayer.ViewModels;

public partial class TasteSeedViewModel
{
    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(SelectionSummary));
        foreach (var card in _cards.Values) card.RefreshLocalization();
        if (ErrorMessage != null && _saveFailure != null) ErrorMessage = SaveFailureText(_saveFailure);
        Changed?.Invoke();
    }
}
