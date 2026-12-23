using System.Windows;
using SimplePhoto.Services;

namespace SimplePhoto;

public partial class PeopleWindow : Window
{
    readonly IPhotoStore _db;

    /// <summary>True if names were renamed or removed (photos need re-matching).</summary>
    public bool Changed { get; private set; }

    /// <summary>Set when the user clicks "Show photos": the main window searches for this name.</summary>
    public string? SearchFor { get; private set; }

    public PeopleWindow(IPhotoStore db)
    {
        InitializeComponent();
        WindowFit.Apply(this);
        _db = db;
        Reload();
    }

    void Reload()
    {
        var people = _db.GetPeople();
        PeopleList.ItemsSource = people;
        EmptyText.Visibility = people.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    PhotoDatabase.PersonRow? Selected()
    {
        if (PeopleList.SelectedItem is PhotoDatabase.PersonRow p) return p;
        MessageBox.Show(this, "Please select a person in the list first.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
        return null;
    }

    /// <summary>Set when the user clicks "Name faces in groups": the main window opens that window next.</summary>
    public bool OpenGroups { get; private set; }

    void Groups_Click(object sender, RoutedEventArgs e)
    {
        OpenGroups = true;
        Close();
    }

    void Show_Click(object sender, RoutedEventArgs e)
    {
        if (Selected() is not { } p) return;
        SearchFor = p.Name;
        Close();
    }

    void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (Selected() is not { } p) return;
        var dlg = new NameFaceWindow(null, p.Name, []) { Owner = this, Title = "Rename " + p.Name };
        dlg.IgnoreButton.Visibility = Visibility.Collapsed;
        dlg.ClearButton.Visibility = Visibility.Collapsed;
        dlg.FaceImage.Visibility = Visibility.Collapsed;
        if (dlg.ShowDialog() != true || dlg.PersonName == p.Name) return;
        _db.RenamePerson(p.Id, dlg.PersonName);
        Changed = true;
        Reload();
    }

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Selected() is not { } p) return;
        if (MessageBox.Show(this, $"Remove \"{p.Name}\"? Their name is taken off all photos in SimplePhotoCatalog (and out of the files the next time you press Start with Preview only off).",
                "Remove person", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _db.DeletePerson(p.Id);
        Changed = true;
        Reload();
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
