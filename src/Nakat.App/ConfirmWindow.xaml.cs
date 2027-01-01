using System.Windows;

namespace Nakat.App;

/// <summary>Подтверждение необратимого действия. По умолчанию выбрана отмена, опасная кнопка включается только после галочки.</summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string text, IEnumerable<string> items, string check, string action)
    {
        InitializeComponent();
        Look.Dress(this);
        Heading.Text = title;
        Body.Text = text;
        Items.ItemsSource = items.ToList();
        AgreeText.Text = check;
        Agree.Visibility = check.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Ok.Content = action;
        Ok.IsEnabled = check.Length == 0;
        Loaded += (_, _) => No.Focus();
    }

    void OnAgree(object sender, RoutedEventArgs e) => Ok.IsEnabled = Agree.IsChecked == true;
    void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
