using System.Windows;
using System.Windows.Controls;
using AIBlogGarden.ViewModels;

namespace AIBlogGarden.Views;

public partial class ArticleEditorView : UserControl
{
    public ArticleEditorView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldVm)
        {
            oldVm.RequestInsertTextInBodyEditor -= OnRequestInsertText;
            oldVm.GetSelectedBodyTextFunc = null;
            oldVm.ReplaceSelectedBodyTextAction = null;
        }

        if (e.NewValue is MainViewModel vm)
        {
            vm.RequestInsertTextInBodyEditor += OnRequestInsertText;
            vm.GetSelectedBodyTextFunc = () => string.IsNullOrEmpty(BodyTextBox.SelectedText) ? null : BodyTextBox.SelectedText;
            vm.ReplaceSelectedBodyTextAction = replacement =>
            {
                var start = BodyTextBox.SelectionStart;
                var len = BodyTextBox.SelectionLength;
                if (len > 0)
                {
                    var text = BodyTextBox.Text;
                    BodyTextBox.Text = text[..start] + replacement + text[(start + len)..];
                    BodyTextBox.CaretIndex = start + replacement.Length;
                }
            };
        }
    }

    private void OnRequestInsertText(object? sender, string snippet)
    {
        InsertAtCaret(snippet);
    }

    private void InsertAtCaret(string snippet)
    {
        var idx = BodyTextBox.CaretIndex;
        var text = BodyTextBox.Text ?? string.Empty;
        BodyTextBox.Text = text.Insert(idx, snippet);
        BodyTextBox.CaretIndex = idx + snippet.Length;
        BodyTextBox.Focus();
    }

    private void InsertH2_Click(object sender, RoutedEventArgs e) => InsertAtCaret("\n## 見出し\n");
    private void InsertH3_Click(object sender, RoutedEventArgs e) => InsertAtCaret("\n### 小見出し\n");

    private void InsertBold_Click(object sender, RoutedEventArgs e)
    {
        if (BodyTextBox.SelectionLength > 0)
        {
            var sel = BodyTextBox.SelectedText;
            var start = BodyTextBox.SelectionStart;
            BodyTextBox.Text = BodyTextBox.Text.Remove(start, BodyTextBox.SelectionLength).Insert(start, $"**{sel}**");
            BodyTextBox.CaretIndex = start + sel.Length + 4;
        }
        else
        {
            InsertAtCaret("**強調テキスト**");
        }
    }

    private void InsertQuote_Click(object sender, RoutedEventArgs e) => InsertAtCaret("\n> 引用テキスト\n");
    private void InsertList_Click(object sender, RoutedEventArgs e) => InsertAtCaret("\n- 項目1\n- 項目2\n");
}
