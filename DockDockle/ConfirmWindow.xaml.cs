using System.Windows;

namespace DockDockle;

/// <summary>はい / いいえ の確認ダイアログ。Windows の標準ダイアログと違い、ダークモードに従う。</summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string message, string yes = "はい(_Y)", string no = "いいえ(_N)")
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        YesButton.Content = yes;
        NoButton.Content = no;
    }

    private void Yes_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
