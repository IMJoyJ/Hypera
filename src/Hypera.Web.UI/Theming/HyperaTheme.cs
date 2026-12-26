using MudBlazor;

namespace Hypera.Web.UI.Theming;

public static class HyperaTheme
{
    private static readonly string[] s_sansFontFamily =
    [
        "IBM Plex Sans",
        "-apple-system",
        "BlinkMacSystemFont",
        "Segoe UI",
        "PingFang SC",
        "Hiragino Sans",
        "Microsoft YaHei",
        "Yu Gothic UI",
        "Noto Sans SC",
        "Noto Sans JP",
        "sans-serif",
    ];

    public static MudTheme Theme { get; } = new()
    {
        PaletteDark = new PaletteDark
        {
            Primary = "#1CC5B3",
            PrimaryDarken = "#149E90",
            PrimaryLighten = "#4DE0CF",
            PrimaryContrastText = "#041E1C",
            Secondary = "#8E9DAE",
            SecondaryContrastText = "#0B0E12",
            Tertiary = "#38BDF8",
            TertiaryContrastText = "#061923",
            Info = "#38BDF8",
            Success = "#10B981",
            Warning = "#F59E0B",
            Error = "#F43F5E",
            Background = "#0B0E12",
            BackgroundGray = "#07090C",
            Surface = "#12171E",
            DrawerBackground = "#0E1218",
            DrawerText = "#D6E0EB",
            DrawerIcon = "#8E9DAE",
            AppbarBackground = "#0B0E12",
            AppbarText = "#E8EEF5",
            TextPrimary = "#E8EEF5",
            TextSecondary = "#8E9DAE",
            TextDisabled = "rgba(142, 157, 174, 0.45)",
            ActionDefault = "#8E9DAE",
            ActionDisabled = "rgba(142, 157, 174, 0.35)",
            ActionDisabledBackground = "rgba(142, 157, 174, 0.10)",
            LinesDefault = "#212B36",
            LinesInputs = "#314050",
            TableLines = "#1C2530",
            TableStriped = "rgba(142, 157, 174, 0.035)",
            TableHover = "rgba(28, 197, 179, 0.06)",
            Divider = "#1F2934",
            DividerLight = "#182029",
            HoverOpacity = 0.06,
            Dark = "#090C10",
            Black = "#06080B",
            OverlayDark = "rgba(6, 8, 11, 0.72)",
        },
        PaletteLight = new PaletteLight
        {
            Primary = "#0F766E",
            PrimaryDarken = "#0B5D57",
            PrimaryLighten = "#149187",
            PrimaryContrastText = "#FFFFFF",
            Secondary = "#4A5968",
            SecondaryContrastText = "#FFFFFF",
            Tertiary = "#0284C7",
            TertiaryContrastText = "#FFFFFF",
            Info = "#0284C7",
            Success = "#059669",
            Warning = "#B45309",
            Error = "#BE123C",
            Background = "#F3F5F7",
            BackgroundGray = "#E8EDF2",
            Surface = "#FFFFFF",
            DrawerBackground = "#ECEFF3",
            DrawerText = "#1E293B",
            DrawerIcon = "#4A5968",
            AppbarBackground = "#F3F5F7",
            AppbarText = "#0F1720",
            TextPrimary = "#0F1720",
            TextSecondary = "#4A5968",
            TextDisabled = "rgba(74, 89, 104, 0.45)",
            ActionDefault = "#4A5968",
            ActionDisabled = "rgba(74, 89, 104, 0.38)",
            ActionDisabledBackground = "rgba(74, 89, 104, 0.08)",
            LinesDefault = "#D7E0E7",
            LinesInputs = "#B5C2CE",
            TableLines = "#DDE4EB",
            TableStriped = "rgba(15, 23, 32, 0.02)",
            TableHover = "rgba(15, 118, 110, 0.045)",
            Divider = "#D7E0E7",
            DividerLight = "#E6ECF1",
            HoverOpacity = 0.05,
            OverlayLight = "rgba(15, 23, 32, 0.42)",
        },
        Typography = new Typography
        {
            Default = new DefaultTypography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "0.9375rem",
                FontWeight = "400",
                LineHeight = "1.55",
                LetterSpacing = "0",
            },
            H1 = new H1Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "2.125rem",
                FontWeight = "700",
                LineHeight = "1.15",
                LetterSpacing = "-0.03em",
            },
            H2 = new H2Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "1.125rem",
                FontWeight = "600",
                LineHeight = "1.3",
                LetterSpacing = "-0.015em",
            },
            H3 = new H3Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "0.9375rem",
                FontWeight = "600",
                LineHeight = "1.4",
                LetterSpacing = "-0.01em",
            },
            H4 = new H4Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "1.125rem",
                FontWeight = "600",
                LineHeight = "1.3",
                LetterSpacing = "-0.015em",
            },
            H5 = new H5Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "1.125rem",
                FontWeight = "600",
                LineHeight = "1.3",
                LetterSpacing = "-0.015em",
            },
            H6 = new H6Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "1.125rem",
                FontWeight = "600",
                LineHeight = "1.3",
                LetterSpacing = "-0.015em",
            },
            Subtitle1 = new Subtitle1Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "1.125rem",
                FontWeight = "600",
                LineHeight = "1.35",
                LetterSpacing = "-0.015em",
            },
            Subtitle2 = new Subtitle2Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "0.9375rem",
                FontWeight = "600",
                LineHeight = "1.45",
                LetterSpacing = "-0.005em",
            },
            Body1 = new Body1Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "0.9375rem",
                FontWeight = "400",
                LineHeight = "1.55",
                LetterSpacing = "0",
            },
            Body2 = new Body2Typography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "0.8125rem",
                FontWeight = "400",
                LineHeight = "1.45",
                LetterSpacing = "0",
            },
            Button = new ButtonTypography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "0.8125rem",
                FontWeight = "600",
                LineHeight = "1.4",
                LetterSpacing = "0",
                TextTransform = "none",
            },
            Caption = new CaptionTypography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "0.8125rem",
                FontWeight = "400",
                LineHeight = "1.4",
                LetterSpacing = "0",
            },
            Overline = new OverlineTypography
            {
                FontFamily = s_sansFontFamily,
                FontSize = "0.8125rem",
                FontWeight = "500",
                LineHeight = "1.4",
                LetterSpacing = "0",
                TextTransform = "none",
            },
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "8px",
            AppbarHeight = "56px",
            DrawerWidthLeft = "240px",
        },
        ZIndex = new ZIndex
        {
            Tooltip = 2200,
        },
    };
}
