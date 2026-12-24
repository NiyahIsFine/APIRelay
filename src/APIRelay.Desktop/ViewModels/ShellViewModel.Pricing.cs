using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using APIRelay.Desktop.Services;

namespace APIRelay.Desktop.ViewModels;

internal sealed partial class ShellViewModel
{
    private string priceSearch = "";
    private ModelCostConfig? selectedPrice;
    private bool hasPriceErrors;
    private bool replacingPrices, priceSaveQueued;
    private readonly HashSet<ModelCostConfig> observedPrices = [];
    public bool HasPriceErrors
    {
        get => hasPriceErrors;
        set
        {
            if (!Set(ref hasPriceErrors, value)) return;
            if (!value) QueuePriceSave();
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public ObservableCollection<ModelCostConfig> Prices { get; } = [];
    public ICollectionView PricesView { get; private set; } = null!;
    public string PriceSearch { get => priceSearch; set { Set(ref priceSearch, value); PricesView.Refresh(); } }
    public ModelCostConfig? SelectedPrice { get => selectedPrice; set => Set(ref selectedPrice, value); }
    public ICommand RefreshPricesCommand { get; private set; } = null!;
    public ICommand ResetPricesCommand { get; private set; } = null!;
    public ICommand AddPriceCommand { get; private set; } = null!;
    public ICommand RemovePriceCommand { get; private set; } = null!;
    private void InitializePricingCommands()
    {
        foreach (var price in engine.ModelCosts) Prices.Add(price);
        Prices.CollectionChanged += OnPricesChanged;
        ObservePrices();
        PricesView = CollectionViewSource.GetDefaultView(Prices);
        PricesView.Filter = o => o is ModelCostConfig p && p.ModelName.Contains(PriceSearch, StringComparison.OrdinalIgnoreCase);
        RefreshPricesCommand = Command(async () =>
        {
            var reference = await ModelsDevPricing.FetchAsync(metadataClient, lifetime.Token);
            var existing = Prices.Where(p => p.ModelName.Length > 0).GroupBy(p => p.ModelName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
            foreach (var price in reference)
            {
                if (existing.TryGetValue(price.ModelName, out var current) && current.Overwrite) continue;
                existing[price.ModelName] = new()
                {
                    ModelName = price.ModelName,
                    InputCostPerMillion = price.InputCostPerMillion,
                    ReferencePrice = true,
                    OutputCostPerMillion = price.OutputCostPerMillion,
                    CacheHitCostPerMillion = price.CacheHitCostPerMillion ?? price.InputCostPerMillion,
                    CacheCreationCostPerMillion = price.CacheCreationCostPerMillion ?? price.InputCostPerMillion
                };
            }
            ReplacePrices(existing.Values.OrderBy(p => p.ModelName));
            Notify(T.Chinese ? "参考价格已更新并保存。" : "Reference prices updated and saved.");
        }, () => !HasPriceErrors);
        ResetPricesCommand = Command(() =>
        {
            if (!DialogService.Confirm(T["ResetConfirm"])) return;
            ReplacePrices(DefaultPrices());
            Notify(T.Chinese ? "默认价格已恢复并保存。" : "Default prices restored and saved.");
        });
        AddPriceCommand = Command(() =>
        {
            PriceSearch = "";
            SelectedPrice = new() { ModelName = "", Overwrite = true };
            Prices.Insert(0, SelectedPrice);
        });
        RemovePriceCommand = Command(() => { if (SelectedPrice != null) Prices.Remove(SelectedPrice); }, () => SelectedPrice != null);
    }
    private void ObservePrices()
    {
        foreach (var price in Prices)
            if (observedPrices.Add(price)) price.PropertyChanged += OnPriceChanged;
    }
    private void OnPricesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var price in observedPrices) price.PropertyChanged -= OnPriceChanged;
            observedPrices.Clear();
            ObservePrices();
        }
        else
        {
            if (e.OldItems != null)
                foreach (ModelCostConfig price in e.OldItems)
                    if (observedPrices.Remove(price)) price.PropertyChanged -= OnPriceChanged;
            if (e.NewItems != null)
                foreach (ModelCostConfig price in e.NewItems)
                    if (observedPrices.Add(price)) price.PropertyChanged += OnPriceChanged;
        }
        if (!replacingPrices) QueuePriceSave();
    }
    private void OnPriceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (replacingPrices) return;
        if (sender is ModelCostConfig price && e.PropertyName is not (nameof(ModelCostConfig.Overwrite) or nameof(ModelCostConfig.ReferencePrice)))
            price.Overwrite = true;
        QueuePriceSave();
    }
    private void QueuePriceSave()
    {
        if (priceSaveQueued || lifetime.IsCancellationRequested) return;
        priceSaveQueued = true;
        // Let WPF report binding validation errors before persisting an edit.
        dispatcher.BeginInvoke(new Action(SavePriceChanges), DispatcherPriority.Background);
    }
    private void SavePriceChanges()
    {
        if (!priceSaveQueued) return;
        priceSaveQueued = false;
        if (HasPriceErrors || lifetime.IsCancellationRequested) return;
        try
        {
            engine.SavePrices(Prices);
            QueueRefresh();
            Notify(T["Saved"]);
        }
        catch (Exception ex) { ShowError(ex); }
    }
    private void ReplacePrices(IEnumerable<ModelCostConfig> prices)
    {
        var updated = prices.ToArray();
        // Persist the complete replacement, not intermediate Clear/Add states.
        engine.SavePrices(updated);
        replacingPrices = true;
        try
        {
            Prices.Clear();
            foreach (var price in updated) Prices.Add(price);
        }
        finally { replacingPrices = false; }
        QueueRefresh();
    }
}
