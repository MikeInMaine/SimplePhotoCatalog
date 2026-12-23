using System.Windows;
using System.Windows.Media.Imaging;

namespace SimplePhoto;

public partial class NameFaceWindow : Window
{
    public enum Result { Named, Ignore, Clear }

    public Result Choice { get; private set; }
    public string PersonName { get; private set; } = "";

    public NameFaceWindow(BitmapSource? face, string currentName, IReadOnlyList<string> knownNames)
    {
        InitializeComponent();
        Services.WindowFit.Apply(this);
        FaceImage.Source = face;
        NameBox.ItemsSource = knownNames;
        NameBox.Text = currentName;
        ClearButton.Visibility = currentName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => NameBox.Focus();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = (NameBox.Text ?? "").Trim().Replace(",", " ");
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Please type a name.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (name.Length > 60) name = name[..60];
        PersonName = name;
        Choice = Result.Named;
        DialogResult = true;
    }

    void Ignore_Click(object sender, RoutedEventArgs e)
    {
        Choice = Result.Ignore;
        DialogResult = true;
    }

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        Choice = Result.Clear;
        DialogResult = true;
    }
}
