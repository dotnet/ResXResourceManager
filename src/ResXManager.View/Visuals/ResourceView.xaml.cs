namespace ResXManager.View.Visuals;

using System;
using System.Composition;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;

using DataGridExtensions;

using Microsoft.Win32;

using ResXManager.Infrastructure;
using ResXManager.Model;
using ResXManager.View.Tools;

using TomsToolbox.Composition;
using TomsToolbox.Essentials;
using TomsToolbox.Wpf;
using TomsToolbox.Wpf.Composition;
using TomsToolbox.Wpf.Composition.AttributedModel;
using TomsToolbox.Wpf.Converters;

/// <summary>
/// Interaction logic for ResourceView.xaml
/// </summary>
[DataTemplate(typeof(ResourceViewModel))]
[Shared]
public partial class ResourceView
{
    private readonly ResourceManager _resourceManager;
    private readonly IConfiguration _configuration;
    private readonly ResourceViewModel _resourceViewModel;
    private readonly ITracer _tracer;

    private object[] _lastSelectedItems = Array.Empty<object>();
    private bool _restoringSelection;

    [ImportingConstructor]
    public ResourceView(IExportProvider exportProvider)
    {
        _resourceManager = exportProvider.GetExportedValue<ResourceManager>();
        _resourceViewModel = exportProvider.GetExportedValue<ResourceViewModel>();
        _configuration = exportProvider.GetExportedValue<IConfiguration>();
        _tracer = exportProvider.GetExportedValue<ITracer>();
        _resourceViewModel.ClearFiltersRequest += ResourceViewModel_ClearFiltersRequest;

        try
        {
            this.SetExportProvider(exportProvider);

            _resourceManager.Loaded += ResourceManager_Loaded;
            _resourceManager.LanguageAdded += ResourceManager_LanguageAdded;

            InitializeComponent();

            var dataGrid = DataGrid;
            dataGrid?.SetupColumns(_resourceManager, _resourceViewModel, _configuration);
            if (dataGrid == null)
                return;

            dataGrid.SelectionChanged += (_, _) =>
            {
                if (_restoringSelection)
                    return;

                if (dataGrid.SelectedItems.Count > 0)
                    _lastSelectedItems = dataGrid.SelectedItems.Cast<object>().ToArray();
            };

            ResXManager.View.Properties.Settings.Default.PropertyChanged += (_, e) =>
            {
                if (!string.Equals(e.PropertyName, nameof(ResXManager.View.Properties.Settings.IsCellSelectionEnabled), StringComparison.Ordinal))
                    return;

                var snapshot = dataGrid.SelectedItems.Count > 0
                    ? dataGrid.SelectedItems.Cast<object>().ToArray()
                    : _lastSelectedItems;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    if (dataGrid.SelectedItems.Count != 0)
                        return;

                    if (snapshot.Length == 0)
                        return;

                    _restoringSelection = true;
                    try
                    {
                        foreach (var item in snapshot)
                        {
                            if (dataGrid.Items.Contains(item))
                                dataGrid.SelectedItems.Add(item);
                        }
                    }
                    finally
                    {
                        _restoringSelection = false;
                    }
                });
            };
        }
        catch (Exception ex)
        {
            exportProvider.TraceXamlLoaderError(ex);
        }
    }

    private void ResourceViewModel_ClearFiltersRequest(object? sender, ResourceTableEntryEventArgs e)
    {
        var filter = DataGrid.Items.Filter;

        if (filter == null)
            return;

        if (filter(e.Entry))
            return;

        DataGrid.GetFilter().Clear();
    }

    private void ResourceManager_Loaded(object? sender, EventArgs e)
    {
        DataGrid.GetFilter().Clear();
        DataGrid.SetupColumns(_resourceManager, _resourceViewModel, _configuration);
    }

    private void ResourceManager_LanguageAdded(object? sender, LanguageEventArgs e)
    {
        DataGrid.CreateNewLanguageColumn(_configuration, e.Language.Culture);
    }

    private void AddLanguage_Click(object? sender, RoutedEventArgs e)
    {
        var existingCultures = _resourceManager.Cultures
            .Select(c => c.Culture)
            .ExceptNullItems();

        var languageSelection = new LanguageSelectionBoxViewModel(existingCultures);

        var window = Window.GetWindow(this);

        if (!ConfirmationDialog.Show(this.GetExportProvider(), languageSelection, Properties.Resources.Title, window).GetValueOrDefault())
            return;

        WaitCursor.Start(this);

        var culture = languageSelection.SelectedLanguage;

        DataGrid.CreateNewLanguageColumn(_configuration, culture);

        if (!_configuration.AutoCreateNewLanguageFiles)
            return;

        if (!_resourceManager.ResourceEntities.All(resourceEntity => _resourceManager.CanEdit(resourceEntity, culture)))
        {
            // nothing left to do, message already shown.
        }
    }

    private void CreateSnapshotCommandConverter_Executing(object? sender, ConfirmedCommandEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            AddExtension = true,
            CheckPathExists = true,
            DefaultExt = ".snapshot",
            Filter = "Snapshots|*.snapshot|All Files|*.*",
            FilterIndex = 0,
            FileName = DateTime.Today.ToString("yyyy_MM_dd", CultureInfo.InvariantCulture)
        };

        if (!dlg.ShowDialog().GetValueOrDefault())
            e.Cancel = true;
        else
            e.Parameter = dlg.FileName;

        WaitCursor.Start(this);
    }

    private void LoadSnapshotCommandConverter_Executing(object? sender, ConfirmedCommandEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            AddExtension = true,
            CheckPathExists = true,
            CheckFileExists = true,
            DefaultExt = ".snapshot",
            Filter = "Snapshots|*.snapshot|All Files|*.*",
            FilterIndex = 0,
            Multiselect = false
        };

        if (!dlg.ShowDialog().GetValueOrDefault())
            e.Cancel = true;
        else
            e.Parameter = dlg.FileName;

        WaitCursor.Start(this);
    }

    private void ExportExcelCommandConverter_Executing(object? sender, ConfirmedCommandEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            AddExtension = true,
            CheckPathExists = true,
            DefaultExt = ".xlsx",
            Filter = "Excel Worksheets|*.xlsx|All Files|*.*",
            FilterIndex = 0,
            FileName = DateTime.Now.ToString("yyyy_MM_dd_HH_mm", CultureInfo.InvariantCulture)
        };

        if (_configuration.ExcelExportMode == ExcelExportMode.Text)
        {
            dlg.DefaultExt = ".txt";
            dlg.Filter = "Text files|*.txt|CSV files|*.csv|All Files|*.*";
        }

        if (!dlg.ShowDialog().GetValueOrDefault())
            e.Cancel = true;
        else
            e.Parameter = new ExportParameters(dlg.FileName, e.Parameter as IResourceScope);

        WaitCursor.Start(this);
    }

    private void ImportExcelCommandConverter_Executing(object? sender, ConfirmedCommandEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            AddExtension = true,
            CheckPathExists = true,
            CheckFileExists = true,
            DefaultExt = ".xlsx",
            Filter = "Exported files|*.xlsx;*.txt;*.csv|All Files|*.*",
            FilterIndex = 0,
            Multiselect = false
        };

        if (!dlg.ShowDialog().GetValueOrDefault())
            e.Cancel = true;
        else
            e.Parameter = dlg.FileName;

        WaitCursor.Start(this);
    }

    private void DeleteCommandConverter_Executing(object? sender, ConfirmedCommandEventArgs e)
    {
        if (MessageBox.Show(Properties.Resources.ConfirmDeleteItems, Properties.Resources.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }
    }

    private void CutCommandConverter_Executing(object? sender, ConfirmedCommandEventArgs e)
    {
        if (MessageBox.Show(Properties.Resources.ConfirmCutItems, Properties.Resources.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }
    }

    private void CommandConverter_Error(object? sender, ErrorEventArgs e)
    {
        var ex = e.GetException();

        if (ex == null)
            return;

        MessageBox.Show(ex.Message, Properties.Resources.Title);

        if (ex is ImportException)
            return;

        _tracer.TraceError(ex.ToString());
    }

    private sealed class ExportParameters : IExportParameters
    {
        public ExportParameters(string? fileName, IResourceScope? scope)
        {
            FileName = fileName;
            Scope = scope;
        }

        public IResourceScope? Scope
        {
            get;
        }

        public string? FileName
        {
            get;
        }
    }
}
