using ColorVision.Archive;
using ColorVision.Archive.ImageLayers;
using ColorVision.Archive.Orbit;
using ColorVision.Archive.SpectralContinuum;
using ColorVision.UI.Views.About;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class ArtGalleryTests
{
    [Fact]
    public void GalleryLoadsOnlyFromSignatureAndReturnsToTheOriginalScene()
    {
        WpfTestHost.Invoke(() =>
        {
            var window = new AboutMsgWindow();
            try
            {
                Assert.Single(window.Pages.Children.Cast<UIElement>());
                Click(Assert.IsType<Button>(window.SignatureHost.Child));
                Assert.Equal(Visibility.Collapsed, window.Exhibition.Visibility);
                Assert.False(window.SpectralScene.MotionEnabled);
                var gallery = Assert.IsType<ArtGallery>(window.Pages.Children[1]);
                Assert.Equal("Layers", gallery.Current.Id);
                Click(gallery.ExpandButton);
                Assert.True(gallery.Expanded);
                gallery.GoBack();
                Assert.False(gallery.Expanded);
                gallery.GoBack();
                Assert.Same(window.Exhibition, Assert.Single(window.Pages.Children.Cast<UIElement>()));
                Assert.Equal(Visibility.Visible, window.Exhibition.Visibility);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void EveryArtworkIsViewOnlyAndNavigationWrapsWithoutWritingSettings()
    {
        WpfTestHost.Invoke(() =>
        {
            var gallery = new ArtGallery(null);
            var first = gallery.Current;
            var seen = new HashSet<string>();
            for (int i = 0; i < ArtGallery.Collection.Length; i++)
            {
                gallery.Measure(new Size(880, 530));
                gallery.Arrange(new Rect(0, 0, 880, 530));
                var mount = Assert.IsType<Border>(gallery.Stage.Child);
                Assert.True(seen.Add(gallery.Current.Id));
                Assert.Equal(gallery.Current.Artist, gallery.ArtistLabel.Text);
                Assert.False(mount.Child.IsHitTestVisible);
                Assert.DoesNotContain(Descendants(mount), x => x is Button or TextBox or StartWindow);
                switch (gallery.Current.Id)
                {
                    case "First":
                    case "Rainbow":
                    case "Wordmark":
                    case "Edition":
                    case "Halo":
                        var images = Descendants(mount).OfType<Image>().ToArray();
                        Assert.NotEmpty(images);
                        Assert.All(images, image => Assert.NotNull(image.Source));
                        if (mount.Child is ClassicAbout classic)
                        {
                            Assert.Contains(gallery.Current.Version, classic.Build.Text);
                            Assert.Equal(gallery.Current.Id == "Rainbow", classic.Confirm.Visibility == Visibility.Visible);
                            if (gallery.Current.Id != "Rainbow")
                                Assert.False(classic.Lettering.Data.Bounds.IsEmpty);
                        }
                        break;
                    case "RedLine":
                        var startup = Assert.IsType<FirstStartup>(mount.Child);
                        Assert.Equal("V1.0.1.13 - 2023/08/02", startup.VersionLabel.Text);
                        Assert.False(startup.Sweep.HasAnimatedProperties);
                        break;
                    case "Layers":
                        Assert.Contains(Descendants(mount), x => x is ImageLayersScene);
                        break;
                    case "Orbit":
                        Assert.Contains(Descendants(mount), x => x is OrbitScene);
                        break;
                    case "LightPath":
                        Assert.Contains(Descendants(mount), x => x is StartupScene);
                        break;
                    case "Spectrum":
                        // The archived print records the plugin's version, independently of the host.
                        Assert.Equal("2026.09.08", gallery.Current.Date);
                        Assert.Equal("2.3.3.13", gallery.Current.Version);
                        Assert.DoesNotContain(Descendants(mount), x => x is AboutArtScene);
                        var spectrum = Assert.Single(Descendants(mount).OfType<SpectrumScene>());
                        gallery.SetAppearance(dark: true, active: false);
                        Assert.True(spectrum.IsDark);
                        Assert.False(spectrum.MotionEnabled);
                        gallery.SetAppearance(dark: false, active: false);
                        Assert.False(spectrum.IsDark);
                        break;
                    case "Iris":
                        var scene = Assert.Single(Descendants(mount).OfType<AboutArtScene>());
                        Assert.Equal(AboutArtwork.Vision, scene.Artwork);
                        break;
                }
                Assert.True(mount.ActualWidth > 0 && mount.ActualHeight > 0);
                gallery.Navigate(1);
            }
            Assert.Equal(ArtGallery.Collection.Length, seen.Count);
            Assert.Contains("Spectrum", seen);
            Assert.Equal(first, gallery.Current);
            gallery.Navigate(-1);
            Assert.Equal("Edition", gallery.Current.Id);
        });
    }

    [Theory]
    [InlineData("zh-CN", "流光字标")]
    [InlineData("zh-TW", "流光字標")]
    [InlineData("en-US", "Wordmark in Motion")]
    public void TimelineKeepsCreditsWithTheArtworkAcrossLanguages(string language, string wordmark)
    {
        WpfTestHost.Invoke(() =>
        {
            var previous = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                var gallery = new ArtGallery(null);
                Assert.Equal(["First", "Rainbow", "RedLine", "Wordmark", "Halo", "Edition", "Layers", "Orbit", "Spectrum", "Iris", "LightPath"],
                    ArtGallery.Collection.Select(item => item.Id));
                Assert.Equal(ArtGallery.Collection.OrderBy(item => item.Date, StringComparer.Ordinal), ArtGallery.Collection);
                foreach (Button tick in gallery.Rail.Children)
                {
                    Click(tick);
                    var item = gallery.Current;
                    string artist = item.Id switch
                    {
                        "Layers" or "Orbit" or "Spectrum" => "GPT-6 Astra",
                        "Iris" or "LightPath" => "GPT-6",
                        _ => "Xin"
                    };
                    Assert.Equal(artist, gallery.ArtistLabel.Text);
                    Assert.Contains(artist, Assert.IsType<string>(tick.ToolTip));
                    Assert.NotEqual(item.Id, gallery.NameLabel.Text);
                    Assert.NotEqual(item.Id + "Note", gallery.Description.Text);
                    if (item.Id == "Wordmark") Assert.Equal(wordmark, gallery.NameLabel.Text);
                }
            }
            finally { CultureInfo.CurrentUICulture = previous; }
        });
    }

    [Fact]
    public void CategoryTabsKeepMatchingArtworkAndWrapNavigationWithinTheCategory()
    {
        WpfTestHost.Invoke(() =>
        {
            var gallery = new ArtGallery(null);
            Assert.True(gallery.AllTab.IsChecked);
            Assert.Equal(11, gallery.Rail.Children.Count);

            gallery.AboutTab.IsChecked = true;
            Assert.Equal("Layers", gallery.Current.Id);
            Assert.Equal(7, gallery.Rail.Children.Count);
            Click(gallery.NextButton);
            Assert.Equal("Spectrum", gallery.Current.Id);

            gallery.SplashTab.IsChecked = true;
            Assert.Equal("RedLine", gallery.Current.Id);
            Assert.Equal(4, gallery.Rail.Children.Count);
            Click(gallery.PreviousButton);
            Assert.Equal("LightPath", gallery.Current.Id);
            Click(gallery.NextButton);
            Assert.Equal("RedLine", gallery.Current.Id);

            gallery.AllTab.IsChecked = true;
            Assert.Equal("RedLine", gallery.Current.Id);
            Assert.Equal(11, gallery.Rail.Children.Count);
        });
    }

    [Fact]
    public void FavoritesIntersectEachCategoryAndRemovingItsLastFavoriteKeepsTheArtwork()
    {
        WpfTestHost.Invoke(() =>
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "{}");
                var store = new ConfigHandler { ConfigFilePath = path };
                store.LoadConfigs();
                var gallery = new ArtGallery(store);
                Click(gallery.FavoriteButton); // Layers
                gallery.Navigate(1);
                Click(gallery.FavoriteButton); // Orbit
                Click(gallery.FilterButton);
                Assert.Equal(2, gallery.Rail.Children.Count);

                gallery.AboutTab.IsChecked = true;
                Assert.Equal("Layers", gallery.Current.Id);
                Assert.False(gallery.NextButton.IsEnabled);
                Assert.True(gallery.SplashTab.IsEnabled);
                gallery.SplashTab.IsChecked = true;
                Assert.Equal("Orbit", gallery.Current.Id);
                Assert.Single(gallery.Rail.Children.Cast<UIElement>());
                Click(gallery.FavoriteButton);
                Assert.True(gallery.SplashTab.IsChecked);
                Assert.Equal("Orbit", gallery.Current.Id);
                Assert.Equal(4, gallery.Rail.Children.Count);

                gallery.AboutTab.IsChecked = true;
                Click(gallery.FilterButton);
                Assert.False(gallery.SplashTab.IsEnabled);
                Click(gallery.FavoriteButton);
                Assert.True(gallery.SplashTab.IsEnabled);
                Assert.False(gallery.FilterButton.IsEnabled);
                Assert.Equal(7, gallery.Rail.Children.Count);
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public void FavoritesSurviveReloadAndRemovingLastFilterItemLeavesAllWorksVisible()
    {
        WpfTestHost.Invoke(() =>
        {
            string path = Path.GetTempFileName();
            try
            {
                var sentinel = JObject.Parse("""{"ThemeConfig":{"StartupTheme":1},"Other":42}""");
                File.WriteAllText(path, sentinel.ToString());
                var handler = new ConfigHandler { ConfigFilePath = path };
                handler.LoadConfigs();
                var gallery = new ArtGallery(handler);
                gallery.Navigate(1);
                Assert.True(JToken.DeepEquals(sentinel, JObject.Parse(File.ReadAllText(path))));
                Click(gallery.FavoriteButton);
                var reloaded = new ConfigHandler { ConfigFilePath = path };
                reloaded.LoadConfigs();
                var reopened = new ArtGallery(reloaded);
                Click(reopened.FilterButton);
                Assert.Equal("Orbit", reopened.Current.Id);
                Assert.Equal("GPT-6 Astra", reopened.ArtistLabel.Text);
                Assert.False(reopened.NextButton.IsEnabled);
                Click(reopened.FavoriteButton);
                Assert.False(reopened.FilterButton.IsEnabled);
                Assert.True(reopened.NextButton.IsEnabled);
                var saved = JObject.Parse(File.ReadAllText(path));
                Assert.True(saved.Remove(typeof(ArtworkConfig).FullName!));
                Assert.True(JToken.DeepEquals(sentinel, saved));
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public void FailedWriteDoesNotPublishABookmark()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{");
            var config = new ArtworkConfig();
            Assert.False(config.Toggle("Orbit", new ConfigHandler { ConfigFilePath = path }));
            Assert.Empty(config.Favorites);
            Assert.Equal("{", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
