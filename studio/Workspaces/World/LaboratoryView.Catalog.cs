using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private const string Racing = "Flight & Racing";
    private static readonly (string Name,string Color,string Icon)[] Sections =
    [
        ("Favorites","#FFCB2D","M12,1 L15,8 23,9 17,15 18.5,23 12,19 5.5,23 7,15 1,9 9,8 Z"),
        ("Recent","#43CCFF","M12,2 A10,10 0 1 1 11.99,2 M12,6 V12 L17,14"),
        ("Basic Shapes","#81B3FF","M3,6 L12,2 21,6 21,18 12,22 3,18 Z M3,6 L12,10 21,6 M12,10 V22"),
        ("Obstacles","#FF9C24","M2,22 H22 L20,18 H4 Z M5,18 L10,2 H14 L19,18 M8,9 H16 M7,13 H17"),
        (Racing,"#75F7D5","M3,23 V2 H22 V15 H3 M3,8 H22 M9,2 V15 M16,2 V15 M3,2 L9,8 16,2 22,8 16,15 9,8 3,15"),
        ("Vision & Markers","#CD85FF","M12,4 A8,8 0 1 1 11.99,4 M12,1 V8 M1,12 H8 M16,12 H23 M12,16 V23 M12,11 V13"),
        ("Architecture","#70D8E9","M2,22 V10 H8 V4 L12,1 16,4 V10 H22 V22 Z M8,10 V22 M16,10 V22 M12,6 V8 M12,11 V13 M12,16 V18"),
        ("Furniture","#F58CC6","M5,15 V5 Q5,3 7,3 H17 Q19,3 19,5 V15 M3,15 H21 V19 H3 Z M6,19 L4,23 M18,19 L20,23"),
        ("Industrial","#B49CFF","M2,22 V10 L8,6 V12 L14,7 V13 H17 V2 H21 V22 Z M6,17 H8 M12,17 H14"),
        ("Nature","#A2F658","M4,20 C-1,5 10,3 22,2 Q23,22 4,20 L1,23 M4,20 L17,7 M9,15 V10 M10,14 H16"),
        ("Lighting","#FFE254","M8,18 C8,14 4,14 4,9 A8,8 0 1 1 20,9 C20,14 16,14 16,18 Z M9,22 H15 M12,18 V11"),
        ("Custom","#FF77A1","M2,7 L12,2 22,7 V18 L12,23 2,18 Z M2,7 L12,12 22,7 M12,12 V23 M6,16 H9 M16,16 H19"),
        (PrefabLibrary.Category,"#75F7D5","M12,1 L23,7 12,13 1,7 Z M1,12 L12,18 23,12 M1,17 L12,23 23,17")
    ];

    private sealed record Preferences(string[] Favorites, string[] Recent, double Width,string[]? RecentColors=null);
    private static readonly string PreferencesFile = Path.Combine(StudioWorkspace.StateDirectory,"world-assets.json");
    private readonly HashSet<string> favorites = [];
    private readonly List<string> recent = [];
    private string category = Racing;
    private double panelWidth = 316;
    private bool library = true, assetsOpen = true, inspectorOpen = true, refreshing;
    private Point turnStart;
    private readonly AxisAngleRotation3D spin = new(new Vector3D(0,0,1),0);
    private readonly AxisAngleRotation3D tilt = new(new Vector3D(1,0,0),0);

    public static readonly DependencyProperty StatusTextProperty =
        DependencyProperty.Register(nameof(StatusText), typeof(string), typeof(LaboratoryView), new PropertyMetadata("Ready"));
    public string StatusText
    {
        get => (string)GetValue(StatusTextProperty);
        private set => SetValue(StatusTextProperty,value);
    }

    private void InitializeCatalog()
    {
        try
        {
            if (File.Exists(PreferencesFile) &&
                JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PreferencesFile)) is { } prefs)
            {
                favorites.UnionWith(prefs.Favorites ?? []);
                recent.AddRange((prefs.Recent ?? []).Distinct().Take(12));
                lastColors.AddRange((prefs.RecentColors??[]).Where(c=>c is {Length:7} && c[0]=='#' && c.Skip(1).All(Uri.IsHexDigit)).Distinct().Take(8));
                SetPanelWidth(prefs.Width);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            StatusText = "Could not read asset preferences";
        }
        ReadEquipment();
        var rotation = new Transform3DGroup();
        rotation.Children.Add(new RotateTransform3D(spin));
        rotation.Children.Add(new RotateTransform3D(tilt));
        Product.Transform = rotation;
        foreach (var (name,color,path) in Sections)
        {
            if (name=="Basic Shapes")
                Categories.Children.Add(new Border { Background=(Brush)Resources["Line"],Height=1,Margin=new Thickness(8,10,8,10) });
            var row = new StackPanel { Orientation=Orientation.Horizontal };
            row.Children.Add(new System.Windows.Shapes.Path
            {
                Style=(Style)FindResource("StudioLineIcon"), Data=Geometry.Parse(path),
                Stroke=(Brush)new BrushConverter().ConvertFromString(color)!, Margin=new Thickness(0,0,8,0)
            });
            row.Children.Add(new TextBlock { Text=name, VerticalAlignment=VerticalAlignment.Center });
            var item = new RadioButton { Style=(Style)Resources["Category"],Tag=name,Content=row };
            AutomationProperties.SetName(item,name);
            AutomationProperties.SetAutomationId(item,name.Replace(" ","").Replace("&",""));
            Categories.Children.Add(item);
        }
        FitRows(CatalogArea.ActualHeight);
        Categories.Children.OfType<RadioButton>().First(b => (string)b.Tag==Racing).IsChecked=true;
        AssetResize.DragCompleted += (_,_) => SavePreferences();
        Tiles.PreviewMouseLeftButtonUp += (_,e) =>
        {
            if (ItemsControl.ContainerFromElement(Tiles,e.OriginalSource as DependencyObject) is not ListBoxItem) return;
            if (Active!=null) ShowSelection();
            RememberSelection();
        };
        Tiles.PreviewKeyDown += (_,e) =>
        {
            if (e.Key is Key.Enter or Key.Space) RememberSelection();
        };
    }

    private void SavePreferences()
    {
        try
        {
            Directory.CreateDirectory(StudioWorkspace.StateDirectory);
            string staging = PreferencesFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(staging,JsonSerializer.Serialize(new Preferences([..favorites],[..recent],panelWidth,[..lastColors])));
            File.Move(staging,PreferencesFile,true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = "Could not save asset preferences";
        }
    }

    private void ChooseCategory(object sender, RoutedEventArgs e)
    {
        var item = (RadioButton)sender;
        category = (string)item.Tag;
        if (category==PrefabLibrary.Category) prefabCards=null;
        item.BringIntoView();
        MoveIndicator(item,StudioMotion.SelectionMs);
        if (AssetSearch.Text.Length>0) AssetSearch.Clear();
        else Filter();
    }

    private void FitCatalog(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged) FitRows(e.NewSize.Height);
    }

    private void FitRows(double height)
    {
        if (height<=0) return;
        Resources["AssetCardHeight"]=Math.Clamp(Math.Floor(height/4)-9,86,138);
        double rowHeight=Math.Clamp(Math.Floor((height-24)/Sections.Length),30,36);
        Indicator.Height=rowHeight;
        foreach (var item in Categories.Children.OfType<RadioButton>())
        {
            item.MinHeight=rowHeight;
            if (item.IsChecked==true) MoveIndicator(item,0);
        }
    }

    private void MoveIndicator(RadioButton item, int duration)
    {
        double offset=0;
        foreach (FrameworkElement row in Categories.Children)
        {
            if (row==item) break;
            offset+=row is RadioButton ? Indicator.Height : row.Height+row.Margin.Top+row.Margin.Bottom;
        }
        StudioMotion.Move((TranslateTransform)Indicator.RenderTransform,TranslateTransform.YProperty,offset,duration);
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        if (AssetSearch.Text.Length>0) AssetSearch.Clear();
    }

    private void ChangeSource(object sender, RoutedEventArgs e)
    {
        library = sender == MyAssets;
        StudioMotion.Move((TranslateTransform)SourceLine.RenderTransform,TranslateTransform.XProperty,
            library ? 0 : MyAssets.ActualWidth+4, StudioMotion.SelectionMs);
        HubAvailability.Visibility=library ? Visibility.Collapsed : Visibility.Visible;
        StatusText = library ? "Ready" : "All starter assets are in My Library";
        Filter();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = AssetSearch.Text.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        Filter();
    }

    private void Filter()
    {
        var query = AssetSearch.Text.Trim();
        Indicator.Visibility = query.Length==0 ? Visibility.Visible : Visibility.Hidden;
        bool prefabs=library && category==PrefabLibrary.Category;
        ImportPrefab.Visibility=prefabs ? Visibility.Visible : Visibility.Collapsed;
        ImportModel.Visibility=prefabs ? Visibility.Collapsed : Visibility.Visible;
        if (prefabs)
        {
            FilterPrefabs(query);
            return;
        }
        IEnumerable<WorldAsset> matches = library ? WorldAsset.Library.Concat(customAssets) : WorldAsset.Library;
        if (query.Length>0)
            matches = matches.Where(a => a.Name.Contains(query,StringComparison.OrdinalIgnoreCase)
                || a.Category.Contains(query,StringComparison.OrdinalIgnoreCase));
        else if (category=="Favorites") matches = matches.Where(a => favorites.Contains(a.Id));
        else if (category=="Recent") matches = matches.Where(a => recent.Contains(a.Id)).OrderBy(a=>recent.IndexOf(a.Id));
        else matches = matches.Where(a => a.Category==category);

        var results = matches.ToArray();
        refreshing=true;
        Tiles.ItemsSource=results;
        Tiles.SelectedIndex=results.Length==0 ? -1 : 0;
        refreshing=false;
        if (results.Length>0) Tiles.ScrollIntoView(results[0]);
        NoAssets.Visibility=results.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        NoAssets.Text = query.Length>0 ? "No matching assets." : category switch
        {
            "Favorites" => "Star an asset to keep it here.",
            "Recent" => "Assets you inspect appear here.",
            _ => "No assets available in this category."
        };
        ShowSelection();
    }

    private void AssetSelected(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing) return;
        if (!inspectorOpen && Tiles.SelectedItem != null) ToggleInspector(sender,e);
        ShowSelection();
        RememberSelection();
    }

    private void RememberSelection()
    {
        if (Tiles.SelectedItem is not WorldAsset asset || recent.FirstOrDefault()==asset.Id) return;
        recent.Remove(asset.Id);
        recent.Insert(0,asset.Id);
        if (recent.Count>12) recent.RemoveAt(12);
        SavePreferences();
    }

    private void ShowSelection()
    {
        BrowseCatalog();
        bool selected = Tiles.SelectedItem != null;
        FavoriteAsset.IsEnabled=selected;
        Detail.Visibility=selected ? Visibility.Visible : Visibility.Collapsed;
        NoSelection.Visibility=selected ? Visibility.Collapsed : Visibility.Visible;
        RoomNode.BorderBrush=(Brush)Resources["Line"];
        RoomSize.Visibility=Visibility.Collapsed;
        FavoriteStar.Fill=Brushes.Transparent;
        bool prefab=Tiles.SelectedItem is PrefabCard;
        selectedPrefab=null;
        PrefabPreview.Source=null;
        Turntable.Visibility=prefab ? Visibility.Collapsed : Visibility.Visible;
        PrefabPreview.Visibility=prefab ? Visibility.Visible : Visibility.Collapsed;
        PlaceAsset.IsEnabled=!prefab;
        CopyPreset.Content=prefab ? "Export" : "Copy";
        PresetName.MaxLength=prefab ? 128 : 64;
        if (Tiles.SelectedItem is PrefabCard card)
        {
            ShowPrefab(card);
            return;
        }
        if (Tiles.SelectedItem is not WorldAsset asset)
        {
            Product.Content=null;
            return;
        }
        confirmDelete=null;
        DeletePreset.Content="Delete";
        PresetActions.Visibility=asset.Preset==null ? Visibility.Collapsed : Visibility.Visible;
        PresetName.Text=asset.Name;
        var bounds=asset.Bounds;
        AssetTitle.Text=asset.Name;
        AssetCategory.Text=asset.Category;
        AssetWidth.Text=$"{bounds.SizeX:F2} m";
        AssetHeight.Text=$"{bounds.SizeZ:F2} m";
        AssetDepth.Text=$"{bounds.SizeY:F2} m";
        AssetCollision.Text=asset.Collision;
        Product.Content=asset.Geometry.Model;
        foreach (RotateTransform3D rotation in ((Transform3DGroup)Product.Transform).Children)
            rotation.CenterZ=bounds.SizeZ/2;
        var camera=asset.PreviewCamera();
        Preview.Camera=camera;
        if (StudioMotion.Enabled)
        {
            double width=camera.Width;
            camera.Width=width*1.16;
            StudioMotion.Move(camera,OrthographicCamera.WidthProperty,width,StudioMotion.CameraMs);
        }
        Rotate(0,0,0);
        StudioMotion.Reveal(Detail,StudioMotion.FadeMs,.25);
        FavoriteStar.Fill=favorites.Contains(asset.Id) ? Brushes.Gold : Brushes.Transparent;
    }

    private void Favorite(object sender, RoutedEventArgs e)
    {
        var asset=Active?.Asset ?? Tiles.SelectedItem as WorldAsset;
        if (asset==null) return;
        if (!favorites.Add(asset.Id)) favorites.Remove(asset.Id);
        FavoriteStar.Fill=favorites.Contains(asset.Id) ? Brushes.Gold : Brushes.Transparent;
        SavePreferences();
        if (Active==null && category=="Favorites" && AssetSearch.Text.Length==0) Filter();
    }

    private void StartTurn(object sender, MouseButtonEventArgs e)
    {
        RememberSelection();
        Turntable.Focus();
        if (e.ClickCount==2) { Rotate(0,0); return; }
        turnStart=e.GetPosition(Turntable);
        Turntable.CaptureMouse();
    }

    private void EndTurn(object sender, MouseButtonEventArgs e) => Turntable.ReleaseMouseCapture();
    private void Turn(object sender, MouseEventArgs e)
    {
        if (!Turntable.IsMouseCaptured) return;
        var point=e.GetPosition(Turntable);
        var delta=point-turnStart;
        turnStart=point;
        Rotate(spin.Angle+delta.X,tilt.Angle+delta.Y,0);
    }

    private void TurnKeys(object sender, KeyEventArgs e)
    {
        if (e.Key==Key.Home) Rotate(0,0);
        else if (e.Key is Key.Left or Key.Right) Rotate(spin.Angle+(e.Key==Key.Left ? -25 : 25),tilt.Angle);
        else if (e.Key is Key.Up or Key.Down) Rotate(spin.Angle,tilt.Angle+(e.Key==Key.Up ? -15 : 15));
        else return;
        RememberSelection();
        e.Handled=true;
    }

    private void Rotate(double yaw, double pitch, int duration=StudioMotion.PanelMs)
    {
        if (Tiles.SelectedItem is WorldAsset asset && Preview.Camera is OrthographicCamera camera)
        {
            var size=asset.Bounds;
            double radius=Math.Sqrt(size.SizeX*size.SizeX+size.SizeY*size.SizeY+size.SizeZ*size.SizeZ)/2;
            double fit=radius*2.08*Turntable.ActualWidth/Math.Max(1,Turntable.ActualHeight);
            if (yaw!=0 || pitch!=0)
            {
                if (fit>camera.Width+.001) StudioMotion.Move(camera,OrthographicCamera.WidthProperty,fit,duration);
            }
            else if (duration>0)
                StudioMotion.Move(camera,OrthographicCamera.WidthProperty,asset.PreviewCamera().Width,duration);
        }
        StudioMotion.Move(spin,AxisAngleRotation3D.AngleProperty,yaw,duration);
        StudioMotion.Move(tilt,AxisAngleRotation3D.AngleProperty,Math.Clamp(pitch,-90,90),duration);
    }

    private void CatalogKeys(object sender, KeyEventArgs e)
    {
        if (e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control)
        {
            if (!assetsOpen) ToggleAssets(sender,e);
            AssetSearch.Focus();
            AssetSearch.SelectAll();
            e.Handled=true;
        }
        if (e.Key==Key.Escape && AssetSearch.IsKeyboardFocused)
        {
            AssetSearch.Clear();
            Stage.Focus();
            e.Handled=true;
        }
    }

    private void TileLoaded(object sender, RoutedEventArgs e)
    {
        if (!StudioMotion.Enabled || sender is not Border tile) return;
        int index=Tiles.Items.IndexOf(tile.DataContext);
        if (index<0 || index>=6) return;
        var timeline=new DoubleAnimationUsingKeyFrames { FillBehavior=FillBehavior.Stop };
        timeline.KeyFrames.Add(new DiscreteDoubleKeyFrame(0,TimeSpan.Zero));
        timeline.KeyFrames.Add(new DiscreteDoubleKeyFrame(0,TimeSpan.FromMilliseconds(index*35)));
        timeline.KeyFrames.Add(new EasingDoubleKeyFrame(1,TimeSpan.FromMilliseconds(index*35+180),new CubicEase { EasingMode=EasingMode.EaseOut }));
        tile.BeginAnimation(OpacityProperty,timeline);
    }

    private void TileHover(object sender, MouseEventArgs e)
    {
        var tile=(Border)sender;
        var image=((Grid)tile.Child).Children.OfType<Image>().Single();
        // WPF can share frozen transforms between recycled template instances.
        if (tile.RenderTransform.IsFrozen) tile.RenderTransform=tile.RenderTransform.Clone();
        if (image.RenderTransform.IsFrozen) image.RenderTransform=image.RenderTransform.Clone();
        double scale=tile.IsMouseOver ? 1.035 : 1;
        StudioMotion.Move((TranslateTransform)tile.RenderTransform,TranslateTransform.YProperty,tile.IsMouseOver ? -2 : 0,120);
        StudioMotion.Move((ScaleTransform)image.RenderTransform,ScaleTransform.ScaleXProperty,scale,120);
        StudioMotion.Move((ScaleTransform)image.RenderTransform,ScaleTransform.ScaleYProperty,scale,120);
    }

    private void ToggleAssets(object sender,RoutedEventArgs e)
    {
        assetsOpen=!assetsOpen;
        ShowAssets.Visibility=assetsOpen ? Visibility.Collapsed : Visibility.Visible;
        AssetResize.Visibility=ShowAssets.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        AssetPanel.IsEnabled=assetsOpen;
        StudioMotion.Move(AssetsClip,WidthProperty,assetsOpen ? panelWidth : 0,260);
        (assetsOpen ? HideAssets : ShowAssets).Focus();
    }

    private void ToggleInspector(object sender,RoutedEventArgs e)
    {
        inspectorOpen=!inspectorOpen;
        ShowInspector.Visibility=inspectorOpen ? Visibility.Collapsed : Visibility.Visible;
        InspectorClip.IsEnabled=inspectorOpen;
        StudioMotion.Move(InspectorClip,WidthProperty,inspectorOpen ? 281 : 0,260);
        if (sender!=Tiles) (inspectorOpen ? HideInspector : ShowInspector).Focus();
    }

    private void SetPanelWidth(double width)
    {
        panelWidth=Math.Clamp(width,286,430);
        AssetsClip.BeginAnimation(WidthProperty,null);
        AssetsClip.Width=AssetPanel.Width=panelWidth;

        if (!library) ((TranslateTransform)SourceLine.RenderTransform).X=(panelWidth-28)/2.15;
    }

    private void ResizeAssets(object sender,DragDeltaEventArgs e) => SetPanelWidth(panelWidth+e.HorizontalChange);
    private void ResizeKeys(object sender,KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        SetPanelWidth(panelWidth+(e.Key==Key.Left ? -12 : 12));
        SavePreferences();
        e.Handled=true;
    }
}
