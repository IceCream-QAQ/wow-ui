using WowUI.Mvvm;

namespace WowUI.Demo.Shared;

public sealed class CounterViewModel : ObservableObject
{
    public int Count
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(Summary));
            }
        }
    }

    public string Title
    {
        get;
        set => SetProperty(ref field, value);
    } = "WowUI Token + NImpeller Demo";

    public string Summary => $"Count = {Count}";
    public RelayCommand IncrementCommand { get; }

    public CounterViewModel()
    {
        IncrementCommand = new RelayCommand(() => Count++);
    }
}
