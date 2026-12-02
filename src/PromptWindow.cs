using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace EfixRestore
{
    /// <summary>Small dark dialog that asks for a text answer. Returns null if cancelled.</summary>
    public class PromptWindow : Window
    {
        readonly TextBox _input;

        PromptWindow(Window owner, string title, string message, string defaultValue)
        {
            Owner = owner;
            Title = title;
            Width = 560;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = (Brush)Application.Current.FindResource("Card");

            var root = new StackPanel { Margin = new Thickness(24) };
            root.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 10) });
            root.Children.Add(new ScrollViewer
            {
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = (FontFamily)Application.Current.FindResource("MonoFont"),
                    FontSize = 12.5,
                    Foreground = (Brush)Application.Current.FindResource("Muted")
                }
            });
            _input = new TextBox
            {
                Text = defaultValue ?? "",
                Margin = new Thickness(0, 14, 0, 16),
                Padding = new Thickness(10, 8, 10, 8),
                FontSize = 14,
                Background = (Brush)Application.Current.FindResource("CardHi"),
                Foreground = (Brush)Application.Current.FindResource("Text"),
                CaretBrush = Brushes.White,
                BorderBrush = (Brush)Application.Current.FindResource("Line")
            };
            root.Children.Add(_input);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = new Button { Content = "Cancel", Style = (Style)Application.Current.FindResource("GhostBtn"), Margin = new Thickness(0, 0, 10, 0), IsCancel = true };
            var ok = new Button { Content = "OK", Style = (Style)Application.Current.FindResource("PrimaryBtn"), Padding = new Thickness(26, 9, 26, 9), IsDefault = true };
            ok.Click += (s, e) => { DialogResult = true; };
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);
            root.Children.Add(buttons);
            Content = root;

            Loaded += (s, e) => { _input.Focus(); _input.SelectAll(); };
        }

        public static string Ask(Window owner, string title, string message, string defaultValue)
        {
            var w = new PromptWindow(owner, title, message, defaultValue);
            return w.ShowDialog() == true ? w._input.Text : null;
        }
    }
}
