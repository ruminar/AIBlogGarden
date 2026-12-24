using System.Windows.Controls;
using System.Windows.Input;
using AIBlogGarden.ViewModels;

namespace AIBlogGarden.Views;

public partial class ScheduleAndHistoryView : UserControl
{
    public ScheduleAndHistoryView()
    {
        InitializeComponent();
    }

    private void ScheduleNewTagTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm && vm.AddScheduleDraftTagCommand.CanExecute(null))
        {
            vm.AddScheduleDraftTagCommand.Execute(null);
            e.Handled = true;
        }
    }
}
