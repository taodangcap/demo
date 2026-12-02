using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using ShowCuePlayer.ViewModels;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ShowCuePlayer.Views;

public partial class ShowMediaDeckView : System.Windows.Controls.UserControl
{
    public ShowMediaDeckView()
    {
        InitializeComponent();
    }

    private void ShowCuesPanel_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void ShowCuesPanel_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] rawPaths || rawPaths.Length == 0)
            return;

        var expanded = ExpandDroppedFiles(rawPaths, path =>
            MetadataService.IsVideoOnlyFormat(path) || MetadataService.IsAudioFormat(path));
        if (expanded.Count == 0) return;

        var count = await vm.AddShowCuesFromPathsAsync(expanded);
        vm.StatusMessage = count > 0
            ? $"Đã thả {count} Video/Audio Show Cue vào danh sách"
            : "Không tìm thấy tệp Video/Audio hợp lệ";
    }

    private void SlidePanel_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void SlidePanel_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] rawPaths || rawPaths.Length == 0)
            return;

        var expanded = ExpandDroppedFiles(rawPaths, MetadataService.IsImageFormat);
        if (expanded.Count == 0) return;

        var count = vm.AddSlideImagesFromPaths(expanded);
        vm.StatusMessage = count > 0
            ? $"Đã thả {count} ảnh vào Slide Deck"
            : "Không tìm thấy tệp ảnh hợp lệ";
    }

    private void SlideCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindParentButton(dep) is not null)
            return;

        if (sender is FrameworkElement { DataContext: ShowSlideItem slide }
            && DataContext is MainViewModel vm)
        {
            vm.JumpToSlideCommand.Execute(slide);
        }
    }

    private static System.Windows.Controls.Button? FindParentButton(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is System.Windows.Controls.Button btn) return btn;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static List<string> ExpandDroppedFiles(IEnumerable<string> paths, Func<string, bool> predicate)
    {
        var result = new List<string>();
        foreach (var raw in paths)
        {
            if (Directory.Exists(raw))
            {
                result.AddRange(Directory.EnumerateFiles(raw).Where(predicate).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase));
            }
            else if (File.Exists(raw) && predicate(raw))
            {
                result.Add(raw);
            }
        }
        return result;
    }
}
