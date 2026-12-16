using System.Windows;
using System.Windows.Controls;
using AIBlogGarden.Services;
using AIBlogGarden.ViewModels;

namespace AIBlogGarden.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private void SaveGeminiKey_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        vm.SaveSecret(SecretKeys.GeminiApiKey, GeminiKeyBox.Password);
        GeminiKeyBox.Clear();
    }

    private void ClearGeminiKey_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        vm.ClearSecret(SecretKeys.GeminiApiKey);
        GeminiKeyBox.Clear();
    }

    private void SaveNanoBananaKey_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        vm.SaveSecret(SecretKeys.NanoBananaApiKey, NanoBananaKeyBox.Password);
        NanoBananaKeyBox.Clear();
    }

    private void ClearNanoBananaKey_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        vm.ClearSecret(SecretKeys.NanoBananaApiKey);
        NanoBananaKeyBox.Clear();
    }
}
