using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Octus
{
    internal static class View
    {
        public static T Load<T>(string file)
        {
            using var input = Assembly.GetExecutingAssembly().GetManifestResourceStream(file);
            if (input == null) throw new FileNotFoundException(file);
            return (T)XamlReader.Load(input);
        }

        public static void Init()
        {
            var app = Application.Current ?? new Application();
            app.Resources = Load<ResourceDictionary>("Theme.xaml");
        }

        public static T At<T>(this FrameworkElement root, string name) where T : FrameworkElement =>
            root.FindName(name) as T ?? throw new InvalidOperationException("Control " + name + " was not found.");

        public static void Label(this FrameworkElement root, string name, string value) =>
            root.At<TextBlock>(name).Text = value;

        public static Brush Brush(string name) => (Brush)Application.Current.Resources[name];
        public static SolidColorBrush Color(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        public static ImageSource Mark() => (ImageSource)Application.Current.Resources["Logo"];

        public static DrawingImage Wave(double level = 0, double phase = 0)
        {
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
            {
                dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 600, 116));
                for (int i = 0; i < 119; ++i)
                {
                    double t = i / 118.0;
                    double taper = Math.Sin(t * Math.PI);
                    double trend = 0.7 * Math.Exp(-Math.Pow((t - 0.25) * 11, 2)) +
                        Math.Exp(-Math.Pow((t - 0.47) * 12, 2)) +
                        0.72 * Math.Exp(-Math.Pow((t - 0.68) * 9, 2)) + 0.3 * Math.Exp(-Math.Pow((t - 0.86) * 15, 2));
                    double amp = 0.34 + 0.66 * Math.Abs(Math.Sin(i * 13.37 + phase) * Math.Cos(i * 0.28 - 0.5 * phase));
                    double h = 1.2 + taper * (2 + trend * 36 * amp + level * (9 + amp * 12));
                    byte alpha = (byte)(36 + 208 * Math.Pow(taper, 0.85));
                    var fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 255,
                        (byte)(104 + 78 * t), (byte)(46 + 88 * t)));
                    double y = 56 + 3 * Math.Sin(17 * t + phase);
                    dc.DrawRoundedRectangle(fill, null, new Rect(i * 5.05, y - h, 2.75, 2 * h), 1.4, 1.4);
                }
            }
            drawing.Freeze();
            return new DrawingImage(drawing);
        }
    }
}
