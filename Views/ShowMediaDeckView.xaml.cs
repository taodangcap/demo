using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using ShowCuePlayer.ViewModels;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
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

        var expanded = ExpandDroppedFiles(rawPaths, MetadataService.IsVideoFormat);
        if (expanded.Count == 0) return;

        var count = vm.AddSlideImagesFromPaths(expanded);
        vm.StatusMessage = count > 0
            ? $"Đã thả {count} Ảnh / Video vào Slide Deck"
            : "Không tìm thấy Ảnh hoặc Video hợp lệ";
    }

    private void CueCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if (e.OriginalSource is DependencyObject dep && IsInteractiveControl(dep))
            return;

        if (sender is FrameworkElement { DataContext: ShowStageCueItem cue })
        {
            OpenCueEditor(cue);
            e.Handled = true;
        }
    }

    private void BtnEditShowCue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ShowStageCueItem cue })
            OpenCueEditor(cue);
    }

    private void CuePlayCut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowStageCueItem cue } && DataContext is MainViewModel vm)
            vm.PlayShowCueCutCommand.Execute(cue);
    }

    private void CuePlayFade_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowStageCueItem cue } && DataContext is MainViewModel vm)
            vm.PlayShowCueFadeCommand.Execute(cue);
    }

    private void CueToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowStageCueItem cue } && DataContext is MainViewModel vm)
            vm.ToggleShowCueCommand.Execute(cue);
    }

    private void CueStop_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowStageCueItem cue } && DataContext is MainViewModel vm)
            vm.StopShowCueCommand.Execute(cue);
    }

    private void CueEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowStageCueItem cue })
            OpenCueEditor(cue);
    }

    private void CueRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowStageCueItem cue } && DataContext is MainViewModel vm)
            vm.RemoveShowCueCommand.Execute(cue);
    }

    private void OpenCueEditor(ShowStageCueItem cue)
    {
        if (DataContext is not MainViewModel vm) return;

        var dialog = new ShowDeckEditWindow(cue, vm.GetShowCueHotkeyConflict)
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() == true)
            vm.NotifyShowCueEdited(cue);
    }

    private void SlideCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInteractiveControl(dep))
            return;

        if (sender is FrameworkElement { DataContext: ShowSlideItem slide }
            && DataContext is MainViewModel vm)
        {
            vm.JumpToSlideCommand.Execute(slide);
        }
    }

    private void BtnEditSlide_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ShowSlideItem slide })
            OpenSlideEditor(slide);
    }

    private void SlideJump_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowSlideItem slide } && DataContext is MainViewModel vm)
            vm.JumpToSlideCommand.Execute(slide);
    }

    private void SlideEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowSlideItem slide })
            OpenSlideEditor(slide);
    }

    private void SlideRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShowSlideItem slide } && DataContext is MainViewModel vm)
            vm.RemoveSlideItemCommand.Execute(slide);
    }

    private void OpenSlideEditor(ShowSlideItem slide)
    {
        if (DataContext is not MainViewModel vm) return;

        var dialog = new ShowDeckEditWindow(slide)
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() == true)
            vm.NotifySlideItemEdited(slide);
    }

    private static bool IsInteractiveControl(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Slider)
                return true;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return false;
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
