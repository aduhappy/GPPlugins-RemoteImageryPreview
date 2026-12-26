using System.Globalization;
using RemoteImageryPreview.Services;

namespace RemoteImageryPreview.Models;

public enum TemporalRangePreset
{
    Last30Days,
    Last3Months,
    Last6Months,
    Last1Year,
    AllArchive,
    YearGrowingSeason,
    YearFull,
    CustomRange,
}

public readonly record struct TemporalUiSyncState(
    ImagerySource Source,
    TemporalRangePreset Preset,
    int? SelectedYear,
    DateOnly StartDate,
    DateOnly EndDate,
    bool RequiresUiSync);

/// <summary>
/// Pure-managed temporal selection policy for Scheme A:
/// unified preset dropdown + source-adaptive archive year bounds + growing-season / full-year resolution +
/// CalendarDatePicker custom date parsing &amp; validation + auto-match UI synchronization.
/// </summary>
public static class TemporalSelectionPolicy
{
    public const int WaybackMinYear = 2014;
    public const int Sentinel2MinYear = 2015;
    public const int LandsatMinYear = 1984;
    public const int CdseMinYear = 2015;

    public static readonly IReadOnlyList<(TemporalRangePreset Preset, string Label)> Presets =
    [
        (TemporalRangePreset.Last30Days, "近 30 天"),
        (TemporalRangePreset.Last3Months, "近 3 个月"),
        (TemporalRangePreset.Last6Months, "近 6 个月"),
        (TemporalRangePreset.Last1Year, "近 1 年"),
        (TemporalRangePreset.AllArchive, "全部存档"),
        (TemporalRangePreset.YearGrowingSeason, "按年份（生长季 5–10月）"),
        (TemporalRangePreset.YearFull, "按年份（全年）"),
        (TemporalRangePreset.CustomRange, "自定义日期…"),
    ];

    public static string GetPresetLabel(TemporalRangePreset preset)
    {
        for (int i = 0; i < Presets.Count; i++)
        {
            if (Presets[i].Preset == preset)
            {
                return Presets[i].Label;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unsupported temporal preset.");
    }

    public static int IndexOfPreset(TemporalRangePreset preset)
    {
        for (int i = 0; i < Presets.Count; i++)
        {
            if (Presets[i].Preset == preset)
            {
                return i;
            }
        }

        return 0;
    }

    public static bool RequiresYearPicker(TemporalRangePreset preset) =>
        preset is TemporalRangePreset.YearGrowingSeason or TemporalRangePreset.YearFull;

    public static bool IsCustomRange(TemporalRangePreset preset) =>
        preset == TemporalRangePreset.CustomRange;

    public static bool UsesDirectYearMode(ImagerySource source) =>
        source == ImagerySource.CopernicusCloudless;

    public static TemporalRangePreset GetDefaultPreset(ImagerySource source) => source switch
    {
        ImagerySource.EsriWayback => TemporalRangePreset.AllArchive,
        ImagerySource.CopernicusCloudless => TemporalRangePreset.YearFull,
        _ => TemporalRangePreset.Last1Year,
    };

    public static int GetMinArchiveYear(ImagerySource source) => source switch
    {
        ImagerySource.EsriWayback => WaybackMinYear,
        ImagerySource.Sentinel2L2A => Sentinel2MinYear,
        ImagerySource.LandsatC2L2 => LandsatMinYear,
        ImagerySource.CopernicusCdse => CdseMinYear,
        ImagerySource.CopernicusCloudless => CopernicusEoxClient.MinYear,
        _ => Sentinel2MinYear,
    };

    public static int GetMaxArchiveYear(ImagerySource source, DateOnly today) => source switch
    {
        ImagerySource.CopernicusCloudless => CopernicusEoxClient.MaxYear,
        _ => Math.Max(GetMinArchiveYear(source), today.Year),
    };

    public static int ClampYearForSource(ImagerySource source, int year, DateOnly today)
    {
        int minYear = GetMinArchiveYear(source);
        int maxYear = GetMaxArchiveYear(source, today);
        return Math.Clamp(year, minYear, maxYear);
    }

    public static IReadOnlyList<int> GetAvailableYears(ImagerySource source, DateOnly today)
    {
        int minYear = GetMinArchiveYear(source);
        int maxYear = GetMaxArchiveYear(source, today);
        var years = new List<int>(Math.Max(1, maxYear - minYear + 1));
        for (int year = maxYear; year >= minYear; year--)
        {
            years.Add(year);
        }

        return years;
    }

    public static (DateOnly Start, DateOnly End) ResolveEoxTargetYearRange(int targetYear)
    {
        int clamped = CopernicusEoxClient.ClampYear(targetYear);
        return (new DateOnly(clamped, 1, 1), new DateOnly(clamped, 12, 31));
    }

    public static (DateOnly Start, DateOnly End) ResolvePresetDateRange(
        ImagerySource source,
        TemporalRangePreset preset,
        int? selectedYear,
        DateOnly today)
    {
        int minYear = GetMinArchiveYear(source);
        var archiveStart = new DateOnly(minYear, 1, 1);

        switch (preset)
        {
            case TemporalRangePreset.Last30Days:
                return (today.AddDays(-30), today);

            case TemporalRangePreset.Last3Months:
                return (today.AddMonths(-3), today);

            case TemporalRangePreset.Last6Months:
                return (today.AddMonths(-6), today);

            case TemporalRangePreset.Last1Year:
                return (today.AddYears(-1), today);

            case TemporalRangePreset.AllArchive:
                return archiveStart <= today ? (archiveStart, today) : (today, today);

            case TemporalRangePreset.YearGrowingSeason:
            {
                int targetYear = ClampYearForSource(source, selectedYear ?? GetMaxArchiveYear(source, today), today);
                return ImageryDatePolicy.ComputeGrowingSeasonForYear(targetYear, today);
            }

            case TemporalRangePreset.YearFull:
            {
                int targetYear = ClampYearForSource(source, selectedYear ?? GetMaxArchiveYear(source, today), today);
                var jan1 = new DateOnly(targetYear, 1, 1);
                var dec31 = new DateOnly(targetYear, 12, 31);
                DateOnly end = dec31 <= today ? dec31 : today;
                if (end < jan1)
                {
                    return (jan1, jan1);
                }

                return (jan1, end);
            }

            case TemporalRangePreset.CustomRange:
                return source == ImagerySource.EsriWayback
                    ? (archiveStart <= today ? (archiveStart, today) : (today, today))
                    : (today.AddYears(-1), today);

            default:
                throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unsupported temporal preset.");
        }
    }

    /// <summary>
    /// Resolves a single CalendarDatePicker value from both SelectedDate and Text.
    /// If Text is non-null, Text takes precedence so typed YYYY-MM-DD, cleared textboxes,
    /// and invalid typed strings never silently fall back to a stale SelectedDate.
    /// </summary>
    public static bool TryResolvePickerDate(
        DateTime? selectedDate,
        string? rawText,
        string fieldLabel,
        out DateOnly date,
        out string? error)
    {
        date = default;
        error = null;
        string label = string.IsNullOrWhiteSpace(fieldLabel) ? "日期" : fieldLabel;

        if (rawText is not null)
        {
            string trimmed = rawText.Trim();
            if (trimmed.Length == 0)
            {
                error = $"请选择或输入{label}（格式 YYYY-MM-DD）。";
                return false;
            }

            if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            {
                return true;
            }

            error = $"{label}格式无效（\"{trimmed}\"），请使用 YYYY-MM-DD。";
            return false;
        }

        if (selectedDate.HasValue)
        {
            date = DateOnly.FromDateTime(selectedDate.Value);
            return true;
        }

        error = $"请选择或输入{label}（格式 YYYY-MM-DD）。";
        return false;
    }

    public static bool TryResolveCustomDateRange(
        DateTime? startSelectedDate,
        string? startRawText,
        DateTime? endSelectedDate,
        string? endRawText,
        out DateOnly startDate,
        out DateOnly endDate,
        out string? error)
    {
        startDate = default;
        endDate = default;

        if (!TryResolvePickerDate(startSelectedDate, startRawText, "开始日期", out startDate, out error))
        {
            return false;
        }

        if (!TryResolvePickerDate(endSelectedDate, endRawText, "结束日期", out endDate, out error))
        {
            return false;
        }

        if (startDate > endDate)
        {
            error = $"开始日期（{startDate:yyyy-MM-dd}）不能晚于结束日期（{endDate:yyyy-MM-dd}）。";
            return false;
        }

        error = null;
        return true;
    }

    public static TemporalUiSyncState BuildStateForAutoMatchedYear(
        ImagerySource source,
        int targetYear,
        TemporalRangePreset currentPreset,
        int? currentYear,
        DateOnly currentStart,
        DateOnly currentEnd,
        DateOnly today)
    {
        if (source == ImagerySource.CopernicusCloudless)
        {
            int clamped = CopernicusEoxClient.ClampYear(targetYear);
            (DateOnly s, DateOnly e) = ResolveEoxTargetYearRange(clamped);
            return new TemporalUiSyncState(source, TemporalRangePreset.YearFull, clamped, s, e, RequiresUiSync: true);
        }

        if (source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2 or ImagerySource.CopernicusCdse)
        {
            int clamped = ClampYearForSource(source, targetYear, today);
            (DateOnly s, DateOnly e) = ImageryDatePolicy.ComputeGrowingSeasonForYear(clamped, today);
            return new TemporalUiSyncState(source, TemporalRangePreset.YearGrowingSeason, clamped, s, e, RequiresUiSync: true);
        }

        // Esri Wayback: keep active range if it covers the target year's representative date; otherwise expand to AllArchive.
        int clampedWbYear = ClampYearForSource(ImagerySource.EsriWayback, targetYear, today);
        var probeDate = new DateOnly(clampedWbYear, 8, 1);
        if (probeDate > today)
        {
            probeDate = today;
        }

        if (currentStart <= probeDate && probeDate <= currentEnd)
        {
            return new TemporalUiSyncState(source, currentPreset, currentYear, currentStart, currentEnd, RequiresUiSync: false);
        }

        (DateOnly allStart, DateOnly allEnd) = ResolvePresetDateRange(ImagerySource.EsriWayback, TemporalRangePreset.AllArchive, null, today);
        return new TemporalUiSyncState(source, TemporalRangePreset.AllArchive, null, allStart, allEnd, RequiresUiSync: true);
    }

    public static TemporalUiSyncState BuildStateForAutoMatchedExactDate(
        ImagerySource source,
        DateOnly targetDate,
        TemporalRangePreset currentPreset,
        int? currentYear,
        DateOnly currentStart,
        DateOnly currentEnd,
        DateOnly today)
    {
        if (source == ImagerySource.CopernicusCloudless)
        {
            int clamped = CopernicusEoxClient.ClampYear(targetDate.Year);
            (DateOnly s, DateOnly e) = ResolveEoxTargetYearRange(clamped);
            return new TemporalUiSyncState(source, TemporalRangePreset.YearFull, clamped, s, e, RequiresUiSync: true);
        }

        if (source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2 or ImagerySource.CopernicusCdse)
        {
            (DateOnly s, DateOnly e) = ImageryDatePolicy.ComputeWindowAroundDate(targetDate, today, halfWindowDays: 45);
            return new TemporalUiSyncState(source, TemporalRangePreset.CustomRange, null, s, e, RequiresUiSync: true);
        }

        // Esri Wayback: keep active range if it contains the clamped target date; otherwise expand to AllArchive.
        var minWbDate = new DateOnly(WaybackMinYear, 1, 1);
        DateOnly effectiveTarget = targetDate < minWbDate
            ? minWbDate
            : (targetDate > today ? today : targetDate);

        if (currentStart <= effectiveTarget && effectiveTarget <= currentEnd)
        {
            return new TemporalUiSyncState(source, currentPreset, currentYear, currentStart, currentEnd, RequiresUiSync: false);
        }

        (DateOnly allStart, DateOnly allEnd) = ResolvePresetDateRange(ImagerySource.EsriWayback, TemporalRangePreset.AllArchive, null, today);
        return new TemporalUiSyncState(source, TemporalRangePreset.AllArchive, null, allStart, allEnd, RequiresUiSync: true);
    }
}
