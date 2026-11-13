using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.VisualBasic.FileIO;

namespace IndieGames.BuildManager;

internal sealed class ShaderRecoveryReports
{
    private static readonly Regex ReportSuffix = new(
        @"(?:Reports?|Audit|Manifest):\s*(?=(?:[A-Z]:[\\/]|\\\\))", RegexOptions.IgnoreCase);
    private static readonly Regex ReportPath = new(
        @"(?:[A-Z]:[\\/]|\\\\)[^\r\n]*?\.(?:json|csv)(?=\s*(?:;|$))", RegexOptions.IgnoreCase);
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ComboBox _choices = new() { MinWidth = 280, DisplayMemberPath = nameof(Report.Label) };
    private readonly TextBlock _detail = new() { Text = "Reports appear as shader operations finish.", TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _table = new()
    {
        IsReadOnly = true, AutoGenerateColumns = true, CanUserAddRows = false,
        EnableRowVirtualization = true, EnableColumnVirtualization = true,
    };

    private const string ReportStyles = """
        <ResourceDictionary
            xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <SolidColorBrush x:Key="ReportText" Color="#E5EDF7"/>
            <SolidColorBrush x:Key="ReportMuted" Color="#A6B6CB"/>
            <SolidColorBrush x:Key="ReportSurface" Color="#182435"/>
            <SolidColorBrush x:Key="ReportAlt" Color="#1D2B3D"/>
            <SolidColorBrush x:Key="ReportOutline" Color="#34495F"/>
            <SolidColorBrush x:Key="ReportSelection" Color="#254D72"/>
            <SolidColorBrush x:Key="ReportHover" Color="#263C53"/>

            <Style TargetType="Label">
                <Setter Property="Foreground" Value="{StaticResource ReportText}"/>
                <Setter Property="VerticalAlignment" Value="Center"/>
                <Setter Property="Padding" Value="0,0,10,0"/>
            </Style>
            <Style TargetType="ComboBoxItem">
                <Setter Property="Foreground" Value="{StaticResource ReportText}"/>
                <Setter Property="Background" Value="Transparent"/>
                <Setter Property="Padding" Value="10,6"/>
                <Setter Property="Template">
                    <Setter.Value>
                        <ControlTemplate TargetType="ComboBoxItem">
                            <Border x:Name="ItemBorder" Background="{TemplateBinding Background}" Padding="{TemplateBinding Padding}">
                                <ContentPresenter VerticalAlignment="Center"/>
                            </Border>
                            <ControlTemplate.Triggers>
                                <Trigger Property="IsHighlighted" Value="True">
                                    <Setter TargetName="ItemBorder" Property="Background" Value="{StaticResource ReportHover}"/>
                                </Trigger>
                                <Trigger Property="IsSelected" Value="True">
                                    <Setter TargetName="ItemBorder" Property="Background" Value="{StaticResource ReportSelection}"/>
                                </Trigger>
                            </ControlTemplate.Triggers>
                        </ControlTemplate>
                    </Setter.Value>
                </Setter>
            </Style>
            <Style TargetType="ComboBox">
                <Setter Property="Foreground" Value="{StaticResource ReportText}"/>
                <Setter Property="Background" Value="{StaticResource ReportSurface}"/>
                <Setter Property="BorderBrush" Value="{StaticResource ReportOutline}"/>
                <Setter Property="BorderThickness" Value="1"/>
                <Setter Property="MinHeight" Value="32"/>
                <Setter Property="Template">
                    <Setter.Value>
                        <ControlTemplate TargetType="ComboBox">
                            <Grid>
                                <ToggleButton Focusable="False" ClickMode="Press"
                                    IsChecked="{Binding IsDropDownOpen, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}">
                                    <ToggleButton.Template>
                                        <ControlTemplate TargetType="ToggleButton">
                                            <Border Background="Transparent"/>
                                        </ControlTemplate>
                                    </ToggleButton.Template>
                                </ToggleButton>
                                <Border x:Name="Outline" IsHitTestVisible="False"
                                    Background="{TemplateBinding Background}"
                                    BorderBrush="{TemplateBinding BorderBrush}"
                                    BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="5">
                                    <DockPanel Margin="10,0">
                                        <Path DockPanel.Dock="Right" Data="M 0,0 L 4,4 L 8,0" Stroke="{StaticResource ReportMuted}"
                                              StrokeThickness="1.5" VerticalAlignment="Center" Margin="8,0,0,0"/>
                                        <ContentPresenter Content="{TemplateBinding SelectionBoxItem}"
                                            ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"
                                            ContentTemplateSelector="{TemplateBinding ItemTemplateSelector}"
                                            VerticalAlignment="Center"/>
                                    </DockPanel>
                                </Border>
                                <Popup x:Name="PART_Popup" Placement="Bottom" IsOpen="{TemplateBinding IsDropDownOpen}"
                                       AllowsTransparency="True" Focusable="False">
                                    <Border Background="{StaticResource ReportSurface}" BorderBrush="{StaticResource ReportOutline}"
                                            BorderThickness="1" CornerRadius="5" Padding="2"
                                            MinWidth="{Binding ActualWidth, RelativeSource={RelativeSource TemplatedParent}}"
                                            MaxHeight="{TemplateBinding MaxDropDownHeight}">
                                        <ScrollViewer VerticalScrollBarVisibility="Auto">
                                            <ItemsPresenter/>
                                        </ScrollViewer>
                                    </Border>
                                </Popup>
                            </Grid>
                            <ControlTemplate.Triggers>
                                <Trigger Property="IsMouseOver" Value="True">
                                    <Setter TargetName="Outline" Property="Background" Value="{StaticResource ReportHover}"/>
                                </Trigger>
                                <Trigger Property="IsKeyboardFocusWithin" Value="True">
                                    <Setter TargetName="Outline" Property="BorderBrush" Value="#6BC7FF"/>
                                </Trigger>
                            </ControlTemplate.Triggers>
                        </ControlTemplate>
                    </Setter.Value>
                </Setter>
            </Style>
            <Style TargetType="DataGrid">
                <Setter Property="Background" Value="#111B29"/>
                <Setter Property="Foreground" Value="{StaticResource ReportText}"/>
                <Setter Property="BorderBrush" Value="{StaticResource ReportOutline}"/>
                <Setter Property="RowBackground" Value="{StaticResource ReportSurface}"/>
                <Setter Property="AlternatingRowBackground" Value="{StaticResource ReportAlt}"/>
                <Setter Property="HeadersVisibility" Value="Column"/>
                <Setter Property="GridLinesVisibility" Value="Horizontal"/>
                <Setter Property="HorizontalGridLinesBrush" Value="#2B3B50"/>
                <Setter Property="MinRowHeight" Value="25"/>
                <Setter Property="MaxColumnWidth" Value="340"/>
            </Style>
            <Style TargetType="DataGridColumnHeader">
                <Setter Property="Background" Value="#263950"/>
                <Setter Property="Foreground" Value="{StaticResource ReportText}"/>
                <Setter Property="BorderBrush" Value="{StaticResource ReportOutline}"/>
                <Setter Property="BorderThickness" Value="0,0,1,1"/>
                <Setter Property="FontWeight" Value="SemiBold"/>
                <Setter Property="Padding" Value="8,6"/>
            </Style>
            <Style TargetType="DataGridCell">
                <Setter Property="Foreground" Value="{StaticResource ReportText}"/>
                <Setter Property="BorderThickness" Value="0"/>
                <Style.Triggers>
                    <Trigger Property="IsSelected" Value="True">
                        <Setter Property="Background" Value="{StaticResource ReportSelection}"/>
                    </Trigger>
                </Style.Triggers>
            </Style>
            <Style x:Key="ReportCellText" TargetType="TextBlock">
                <Setter Property="Margin" Value="8,0"/>
                <Setter Property="VerticalAlignment" Value="Center"/>
                <Setter Property="TextTrimming" Value="CharacterEllipsis"/>
                <Setter Property="ToolTip" Value="{Binding Text, RelativeSource={RelativeSource Self}}"/>
            </Style>
        </ResourceDictionary>
        """;

    private sealed record Report(string Path, string Label);

    public void MoveReadyStatus(DockPanel layout, WrapPanel options)
    {
        if (!Move())
            layout.Loaded += MoveOnLoad;

        void MoveOnLoad(object sender, RoutedEventArgs args)
        {
            layout.Loaded -= MoveOnLoad;
            Move();
        }

        bool Move()
        {
            foreach (UIElement child in layout.Children.Cast<UIElement>().ToArray())
            {
                if (child is TextBlock status && IsReady(status))
                {
                    layout.Children.Remove(status);
                    AddStatus(status);
                    return true;
                }
                if (child is Panel wrapper &&
                    wrapper.Children.Count == 1 &&
                    wrapper.Children[0] is TextBlock nestedStatus && IsReady(nestedStatus))
                {
                    wrapper.Children.Remove(nestedStatus);
                    layout.Children.Remove(wrapper);
                    AddStatus(nestedStatus);
                    return true;
                }
            }
            return false;
        }

        static bool IsReady(TextBlock status) =>
            string.Equals(status.Text.Trim(), "Ready", StringComparison.OrdinalIgnoreCase);

        void AddStatus(TextBlock status)
        {
            status.VerticalAlignment = VerticalAlignment.Center;
            status.Margin = new Thickness(4, 0, 0, 6);
            options.Children.Add(status);
        }
    }

    public FrameworkElement CreatePanel()
    {
        var panel = new DockPanel { Margin = new Thickness(0, 0, 0, 8), Height = 220 };
        panel.Resources = (ResourceDictionary)XamlReader.Parse(ReportStyles);
        _detail.Foreground = (Brush)panel.Resources["ReportMuted"];
        _detail.Margin = new Thickness(0, 0, 0, 4);
        _table.AutoGeneratingColumn += (_, args) =>
        {
            if (args.Column is DataGridTextColumn textColumn)
                textColumn.ElementStyle = (Style)panel.Resources["ReportCellText"];
        };
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var label = new Label { Content = "_Report", Target = _choices };
        DockPanel.SetDock(label, Dock.Left);
        heading.Children.Add(label);
        heading.Children.Add(_choices);
        DockPanel.SetDock(heading, Dock.Top);
        panel.Children.Add(heading);
        DockPanel.SetDock(_detail, Dock.Top);
        panel.Children.Add(_detail);
        panel.Children.Add(_table);
        _choices.SelectionChanged += (_, _) => ReadSelected();
        return panel;
    }

    public string Capture(string line)
    {
        var marker = ReportSuffix.Match(line);
        if (!marker.Success) return line;
        var paths = ReportPath.Matches(line, marker.Index + marker.Length);
        if (paths.Count == 0) return line;
        foreach (Match match in paths)
        {
            string path = match.Value;
            if (_paths.Add(path))
            {
                string[] parts = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                int gameRoot = Array.FindLastIndex(parts, p => p.Equals("games", StringComparison.OrdinalIgnoreCase));
                string context = gameRoot >= 0 && gameRoot + 2 < parts.Length
                    ? parts[gameRoot + 1] + " · " + parts[^2]
                    : parts[^2];
                _choices.Items.Add(new Report(path, parts[^1] + " · " + context));
                if (_choices.SelectedIndex < 0) _choices.SelectedIndex = 0;
            }
            else if (_choices.SelectedItem is Report current && _paths.Comparer.Equals(current.Path, path))
                ReadSelected();
        }

        string summary = line[..marker.Index].TrimEnd();
        if (summary.StartsWith("[XBOX] Native effect inspection:", StringComparison.OrdinalIgnoreCase))
            summary += " Xbox payloads only. Windows conversion is a separate step.";
        return summary;
    }

    private void ReadSelected()
    {
        if (_choices.SelectedItem is not Report report) return;
        try
        {
            var rows = report.Path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                ? ReadCsv(report.Path) : ReadJson(report.Path);
            _table.ItemsSource = rows.DefaultView;
            _detail.Text = rows.Rows.Count == 0 ? "This report has no rows." : $"{rows.Rows.Count} rows";
            _detail.ToolTip = report.Path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or MalformedLineException)
        {
            _table.ItemsSource = null;
            _detail.Text = "Could not read report. " + ex.Message;
            _detail.ToolTip = report.Path;
        }
    }

    private static DataTable ReadCsv(string path)
    {
        var table = new DataTable();
        using var parser = new TextFieldParser(path);
        parser.SetDelimiters(",");
        parser.HasFieldsEnclosedInQuotes = true;
        parser.TrimWhiteSpace = false;
        var header = parser.ReadFields() ?? Array.Empty<string>();
        foreach (string field in header)
            AddColumn(table, field);
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields() ?? Array.Empty<string>();
            while (table.Columns.Count < fields.Length) AddColumn(table, "");
            table.Rows.Add(fields.Cast<object>().ToArray());
        }
        return table;
    }

    private static void AddColumn(DataTable table, string field)
    {
        string label = string.IsNullOrWhiteSpace(field) ? $"Column {table.Columns.Count + 1}" : field;
        string name = label;
        for (int suffix = 2; table.Columns.Contains(name); suffix++) name = $"{label} ({suffix})";
        table.Columns.Add(name, typeof(string));
    }

    private static DataTable ReadJson(string path)
    {
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);
        var table = new DataTable();
        table.Columns.Add("Section", typeof(string));
        void AddRow(string section, JsonElement value)
        {
            var row = table.NewRow();
            row["Section"] = section;
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                {
                    string key = property.Name == "Section" ? "Data.Section" : property.Name;
                    if (!table.Columns.Contains(key)) table.Columns.Add(key, typeof(string));
                    row[key] = Format(property.Value);
                }
            }
            else
            {
                if (!table.Columns.Contains("Value")) table.Columns.Add("Value", typeof(string));
                row["Value"] = Format(value);
            }
            table.Rows.Add(row);
        }
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            AddRow("Summary", doc.RootElement);
            foreach (var property in doc.RootElement.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.Array)
                    foreach (var item in property.Value.EnumerateArray()) AddRow(property.Name, item);
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray()) AddRow("Results", item);
        }
        else AddRow("Summary", doc.RootElement);
        return table;
    }

    private static string Format(JsonElement value)
    {
        string text = value.ValueKind switch
        {
            JsonValueKind.Null => "",
            JsonValueKind.String => value.GetString() ?? "",
            _ => value.GetRawText(),
        };
        return text switch
        {
            "XboxNativeNoWindowsFxb" => "Xbox effect · Windows FXB missing",
            "WindowsFxbPresentInContentRuntimeUnverified" => "Windows FXB in Content · runtime unverified",
            _ => text,
        };
    }
}
