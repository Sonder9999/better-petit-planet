namespace BetterPetitPlanet.App.Pages;

public partial class RecipesPageViewModel
{
    private static List<PantryIngredientOptionViewModel> BuildPantryIngredientCatalog(
        IReadOnlyList<RecipeCardViewModel> cards, HashSet<string> selected)
    {
        var freq = new Dictionary<string, (int Count, string IconURL)>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            var seenInRecipe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ing in card.Ingredients)
            {
                string displayName = ing.DisplayName;
                if (string.IsNullOrWhiteSpace(displayName) || !seenInRecipe.Add(displayName))
                {
                    continue;
                }

                if (freq.TryGetValue(displayName, out var existing))
                {
                    string icon = string.IsNullOrWhiteSpace(existing.IconURL) ? ing.IconURL : existing.IconURL;
                    freq[displayName] = (existing.Count + 1, icon);
                }
                else
                {
                    freq[displayName] = (1, ing.IconURL);
                }
            }
        }

        var result = new List<PantryIngredientOptionViewModel>(freq.Count);
        foreach (var kv in freq.OrderByDescending(x => x.Value.Count).ThenBy(x => x.Key, StringComparer.CurrentCulture))
        {
            result.Add(new PantryIngredientOptionViewModel
            {
                Name = kv.Key,
                IconURL = kv.Value.IconURL,
                UsageCount = kv.Value.Count,
                IsSelected = selected.Contains(kv.Key)
            });
        }
        return result;
    }

    private void RefreshVisiblePantryIngredients()
    {
        IEnumerable<PantryIngredientOptionViewModel> source = _allPantryIngredients;
        if (!string.IsNullOrWhiteSpace(PantryIngredientFilter))
        {
            string kw = PantryIngredientFilter.Trim();
            source = source.Where(i => i.Name.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        int limit = IsPantryExpanded ? ExpandedPantryLimit : CollapsedPantryLimit;
        var ordered = source
            .OrderByDescending(i => i.IsSelected)
            .ThenByDescending(i => i.UsageCount)
            .ThenBy(i => i.Name, StringComparer.CurrentCulture)
            .Take(limit)
            .ToList();

        VisiblePantryIngredients.ReplaceRange(ordered);
    }

    [RelayCommand]
    private void TogglePantryMode()
    {
        IsPantryMode = !IsPantryMode;
    }

    [RelayCommand]
    private void TogglePantryIngredient(PantryIngredientOptionViewModel? option)
    {
        if (option is null || string.IsNullOrWhiteSpace(option.Name)) return;
        SetPantryIngredientSelected(option.Name, !option.IsSelected);
    }

    public void SetPantryIngredientSelected(string ingredientName, bool selected)
    {
        if (string.IsNullOrWhiteSpace(ingredientName)) return;
        string key = ingredientName.Trim();
        bool changed = selected
            ? _selectedPantryIngredients.Add(key)
            : _selectedPantryIngredients.Remove(key);

        var opt = _allPantryIngredients.FirstOrDefault(i => string.Equals(i.Name, key, StringComparison.OrdinalIgnoreCase));
        if (opt is not null)
        {
            opt.IsSelected = selected;
        }

        if (!changed) return;
        OnPropertyChanged(nameof(SelectedPantryCount));
        OnPropertyChanged(nameof(HasSelectedPantryIngredients));
        RefreshVisiblePantryIngredients();
        if (IsPantryMode)
        {
            ApplyFilter();
        }
    }

    [RelayCommand]
    private void ClearPantrySelection()
    {
        if (_selectedPantryIngredients.Count == 0) return;
        _selectedPantryIngredients.Clear();
        foreach (var opt in _allPantryIngredients)
        {
            opt.IsSelected = false;
        }

        OnPropertyChanged(nameof(SelectedPantryCount));
        OnPropertyChanged(nameof(HasSelectedPantryIngredients));
        RefreshVisiblePantryIngredients();
        ApplyFilter();
    }

    [RelayCommand]
    private void TogglePantryExpand()
    {
        IsPantryExpanded = !IsPantryExpanded;
        OnPropertyChanged(nameof(PantryExpandLabel));
        RefreshVisiblePantryIngredients();
    }

    [RelayCommand]
    private void SelectGroup(RecipeGroupTabViewModel? tab)
    {
        if (tab is null) return;
        SelectedGroupSlug = tab.Slug;
        foreach (var t in GroupTabs)
        {
            t.IsSelected = string.Equals(t.Slug, tab.Slug, StringComparison.OrdinalIgnoreCase);
        }
        IsConfigPreviewMode = false;
        SelectedDetail = null;
        ApplyFilter();
    }

    [RelayCommand]
    private void SetUnlockFilter(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return;
        UnlockFilter = mode;
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterUnlocked));
        OnPropertyChanged(nameof(IsFilterLocked));
        ApplyFilter();
    }

    [RelayCommand]
    private void CycleSortMode()
    {
        SortMode = SortMode switch
        {
            "Default" => "QualityAsc",
            "QualityAsc" => "QualityDesc",
            _ => "Default"
        };
        OnPropertyChanged(nameof(IsQualitySorted));
        OnPropertyChanged(nameof(SortModeLabel));
        ApplyFilter();
    }

    private void ScheduleSearchFilter(string keyword)
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        int delayMs = string.IsNullOrWhiteSpace(keyword) ? ClearDebounceMs : SearchDebounceMs;
        _ = RunDebouncedFilterAsync(delayMs, cts);
    }

    private async Task RunDebouncedFilterAsync(int delayMs, CancellationTokenSource cts)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, cts.Token);
            }

            if (cts.IsCancellationRequested || !ReferenceEquals(_searchDebounceCts, cts))
            {
                return;
            }

            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            // 防抖取消，忽略过期输入
        }
    }

    private readonly record struct RecipeFilter(string Group, string Unlock, string Keyword, string Sort, bool Pantry, bool Effects);
    private RecipeFilter CaptureFilter() => new(SelectedGroupSlug, UnlockFilter, SearchKeyword, SortMode, IsPantryMode, OnlyWithEffect);

    public void ApplyFilter() => PublishFilterResult(Match(_allCards, CaptureFilter(), _selectedPantryIngredients));

    private static (List<RecipeCardViewModel> Matched, int ReadyCount, int MissingOneCount) Match(
        List<RecipeCardViewModel> cards, RecipeFilter filter, HashSet<string> selected)
    {
        IEnumerable<RecipeCardViewModel> query = cards;

        if (!string.IsNullOrWhiteSpace(filter.Group))
        {
            query = query.Where(r => string.Equals(r.GroupSlug, filter.Group, StringComparison.OrdinalIgnoreCase));
        }

        if (filter.Unlock == "Unlocked")
        {
            query = query.Where(r => r.IsUnlocked);
        }
        else if (filter.Unlock == "Locked")
        {
            query = query.Where(r => !r.IsUnlocked);
        }

        if (filter.Effects)
        {
            query = query.Where(r => r.HasEffect);
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            string kw = filter.Keyword.Trim();
            query = query.Where(r =>
                r.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.TypeName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.GroupName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.EffectName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.Ingredients.Any(i => i.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)));
        }

        bool pantryActive = filter.Pantry && selected.Count > 0;
        int readyCount = 0;
        int missingOneCount = 0;

        List<RecipeCardViewModel> matched;
        if (pantryActive)
        {
            var candidates = new List<(RecipeCardViewModel Card, int Tier)>();
            foreach (var card in query)
            {
                if (card.NormalizedIngredientNames.Count == 0)
                {
                    card.SetPantryMatch(-1, null);
                    continue;
                }

                string? missingName = null;
                int missingCount = 0;
                foreach (var req in card.NormalizedIngredientNames)
                {
                    if (!selected.Contains(req))
                    {
                        missingCount++;
                        missingName ??= req;
                        if (missingCount > 1) break;
                    }
                }

                if (missingCount == 0)
                {
                    card.SetPantryMatch(0, null);
                    candidates.Add((card, 0));
                    readyCount++;
                }
                else if (missingCount == 1)
                {
                    card.SetPantryMatch(1, missingName);
                    candidates.Add((card, 1));
                    missingOneCount++;
                }
                else
                {
                    card.SetPantryMatch(-1, null);
                }
            }

            IOrderedEnumerable<(RecipeCardViewModel Card, int Tier)> ordered = candidates.OrderBy(x => x.Tier);
            ordered = filter.Sort switch
            {
                "QualityAsc" => ordered.ThenBy(x => x.Card.QualityRank),
                "QualityDesc" => ordered.ThenByDescending(x => x.Card.QualityRank),
                _ => ordered.ThenByDescending(x => x.Card.NormalizedIngredientNames.Count)
            };
            matched = ordered.Select(x => x.Card).ToList();
        }
        else
        {
            foreach (var card in cards)
            {
                card.SetPantryMatch(-1, null);
            }

            if (filter.Sort == "QualityAsc")
            {
                query = query.OrderBy(r => r.QualityRank);
            }
            else if (filter.Sort == "QualityDesc")
            {
                query = query.OrderByDescending(r => r.QualityRank);
            }

            matched = query.ToList();
        }

        return (matched, readyCount, missingOneCount);
    }

    private void PublishFilterResult((List<RecipeCardViewModel> Matched, int ReadyCount, int MissingOneCount) result)
    {
        FilterExecutionCount++;
        var (matched, readyCount, missingOneCount) = result;
        PantryReadyCount = readyCount;
        PantryMissingOneCount = missingOneCount;
        OnPropertyChanged(nameof(PantryStatusSummary));

        var finalItems = new List<RecipeCardViewModel>(matched.Count + 1)
        {
            _settingsCard
        };
        finalItems.AddRange(matched);

        FilteredRecipes.ReplaceRange(finalItems);
        RebuildRows();

        OnPropertyChanged(nameof(ActualRecipeCount));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void RebuildRows()
    {
        var rows = CardRow<RecipeCardViewModel>.BuildRows(FilteredRecipes, _columnCount);
        RecipeRows.ReplaceRange(rows);
    }

    partial void OnSearchKeywordChanged(string value)
    {
        if (_initialized)
        {
            ScheduleSearchFilter(value);
        }
    }

    partial void OnOnlyWithEffectChanged(bool value)
    {
        if (_initialized) ApplyFilter();
    }

    partial void OnIsPantryModeChanged(bool value)
    {
        if (_initialized) ApplyFilter();
    }

    partial void OnPantryIngredientFilterChanged(string value)
    {
        RefreshVisiblePantryIngredients();
    }
}
