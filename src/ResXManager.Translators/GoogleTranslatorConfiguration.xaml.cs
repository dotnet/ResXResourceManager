namespace ResXManager.Translators;

using TomsToolbox.Wpf.Composition.AttributedModel;

/// <summary>
/// Interaction logic for GoogleTranslatorConfiguration.xaml
/// </summary>
[DataTemplate(typeof(GoogleTranslator))]
public partial class GoogleTranslatorConfiguration
{
    public GoogleTranslatorConfiguration()
    {
        InitializeComponent();
    }
}