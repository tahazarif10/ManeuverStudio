using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private PrefabCard[]? prefabCards;
    private int prefabRequest;
    private Guid? preferredPrefab;
    private AssemblyPrefab? selectedPrefab;
    private readonly System.Threading.SemaphoreSlim prefabLoader = new(1);

    private sealed class PrefabCard(LaboratoryView owner, PrefabEntry entry) : INotifyPropertyChanged
    {
        internal PrefabEntry Entry => entry;
        public string Name => entry.Name;
        public event PropertyChangedEventHandler? PropertyChanged;
        private ImageSource? thumbnail;
        private bool loading;
        public ImageSource? Thumbnail
        {
            get
            {
                if (thumbnail==null && !loading) Load();
                return thumbnail;
            }
        }

        internal async void Load()
        {
            if (loading) return;
            loading=true;
            await owner.prefabLoader.WaitAsync();
            try
            {
                if (!owner.Tiles.Items.Contains(this)) return;
                thumbnail ??= await Task.Run(()=>PrefabLibrary.CachedThumbnail(entry.Hash));
                if (thumbnail!=null && owner.Tiles.SelectedItem!=this) return;
                var prefab=await Task.Run(()=>PrefabLibrary.Read(entry));
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (!owner.Tiles.Items.Contains(this)) return;
                prefab.Validate();
                var bounds=PrefabBounds(prefab);
                if (bounds.IsEmpty) throw new InvalidDataException("Prefab has no visible objects.");
                try
                {
                    thumbnail ??= PrefabLibrary.Thumbnail(entry.Hash,()=>owner.RenderPrefab(prefab));
                }
                catch (Exception ex) when (PrefabLibrary.FileError(ex))
                {
                    thumbnail=Fallback();
                }
                if (owner.Tiles.SelectedItem==this)
                {
                    owner.selectedPrefab=prefab;
                    owner.PrefabPreview.Source=thumbnail;
                    owner.AssetWidth.Text=$"{bounds.SizeX:F2} m";
                    owner.AssetHeight.Text=$"{bounds.SizeZ:F2} m";
                    owner.AssetDepth.Text=$"{bounds.SizeY:F2} m";
                    owner.AssetCollision.Text=prefab.Objects.Any(o=>o.Visible && !o.StandaloneMarker) ? "Static" : "None";
                    owner.PlaceAsset.IsEnabled=true;
                    if (owner.waitingForPrefab==this)
                    {
                        var drop=owner.prefabDrop;
                        owner.StartPlacement(owner.Tiles,new RoutedEventArgs());
                        if (drop is Point point) owner.ConfirmPlacement(point);
                        else if (System.Windows.Input.Mouse.LeftButton==System.Windows.Input.MouseButtonState.Pressed)
                            owner.Stage.CaptureMouse();
                        else owner.CancelGesture();
                    }
                }
            }
            catch (Exception ex) when (PrefabLibrary.FileError(ex))
            {
                thumbnail=Fallback();
                if (owner.waitingForPrefab==this) owner.CancelGesture();
                if (owner.Tiles.SelectedItem==this)
                {
                    owner.PrefabPreview.Source=thumbnail;
                    owner.StatusText=$"Cannot open prefab: {ex.Message}";
                }
            }
            finally
            {
                loading=false;
                owner.prefabLoader.Release();
                if (thumbnail!=null) PropertyChanged?.Invoke(this,new(nameof(Thumbnail)));
            }
        }

        private static ImageSource Fallback() => new DrawingImage(new GeometryDrawing(null,
            new Pen(Brushes.Gray,1),Geometry.Parse(Sections[^1].Icon)));
    }

    private async void FilterPrefabs(string query)
    {
        int request=++prefabRequest;
        if (prefabCards==null)
        {
            Tiles.ItemsSource=null;
            NoAssets.Text="Loading prefabs…";
            NoAssets.Visibility=Visibility.Visible;
            try
            {
                var index=await Task.Run(PrefabLibrary.Index);
                if (request!=prefabRequest || !library || category!=PrefabLibrary.Category) return;
                prefabCards=index.Entries.Select(e=>new PrefabCard(this,e)).ToArray();
                if (index.Invalid>0) StatusText=$"Skipped {index.Invalid} invalid prefab files.";
            }
            catch (Exception ex) when (PrefabLibrary.FileError(ex))
            {
                if (request==prefabRequest) NoAssets.Text=ex.Message;
                return;
            }
        }
        var matches=prefabCards.Where(c=>c.Entry.Matches(query)).ToArray();
        refreshing=true;
        Tiles.ItemsSource=matches;
        Tiles.SelectedItem=matches.FirstOrDefault(c=>c.Entry.Id==preferredPrefab) ?? matches.FirstOrDefault();
        preferredPrefab=null;
        refreshing=false;
        if (Tiles.SelectedItem!=null) Tiles.ScrollIntoView(Tiles.SelectedItem);
        NoAssets.Text=query.Length==0 ? "Save a selection or import a prefab." : "No matching prefabs.";
        NoAssets.Visibility=matches.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSelection();
    }

    private void ShowPrefab(PrefabCard card)
    {
        selectedPrefab=null;
        Product.Content=null;
        FavoriteAsset.IsEnabled=false;
        AssetTitle.Text=PresetName.Text=card.Name;
        AssetCategory.Text=PrefabLibrary.Category;
        AssetWidth.Text=AssetHeight.Text=AssetDepth.Text=AssetCollision.Text="—";
        PresetActions.Visibility=Visibility.Visible;
        confirmDelete=null;
        DeletePreset.Content="Delete";
        PrefabPreview.Source=card.Thumbnail;
        card.Load();
    }

    private void ManagePrefab(object sender,RoutedEventArgs e)
    {
        try
        {
            PrefabEntry? saved=null;
            if (sender==ImportPrefab)
            {
                var picker=new OpenFileDialog { Filter=PrefabLibrary.Filter };
                if (picker.ShowDialog()!=true) return;
                saved=PrefabLibrary.Store(AssemblyPrefab.Load(picker.FileName));
            }
            else if (sender==CopyPreset || sender==RenamePreset || sender==DeletePreset)
            {
                if (Tiles.SelectedItem is not PrefabCard card) return;
                var entry=card.Entry;
                if (sender==DeletePreset)
                {
                    if (confirmDelete!=entry.Id)
                    {
                        confirmDelete=entry.Id;
                        DeletePreset.Content="Confirm";
                        StatusText="Click Confirm to remove this prefab from My Prefabs. Placed objects are kept.";
                        return;
                    }
                    PrefabLibrary.Delete(entry);
                }
                else if (sender==CopyPreset)
                {
                    var picker=new SaveFileDialog { Filter=PrefabLibrary.Filter, DefaultExt=".maneuverprefab",
                        FileName=string.Concat(entry.Name.Split(Path.GetInvalidFileNameChars()))+".maneuverprefab" };
                    if (picker.ShowDialog()!=true) return;
                    if (Path.GetFullPath(picker.FileName).StartsWith(Path.GetFullPath(PrefabLibrary.Folder)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Export outside the managed prefab library.");
                    PrefabLibrary.Read(entry).Save(picker.FileName);
                    StatusText="Prefab exported.";
                    return;
                }
                else saved=PrefabLibrary.Store(PrefabLibrary.Read(entry) with { Name=PresetName.Text },entry);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(NewPrefabName.Text)) { StatusText="Enter a prefab name."; NewPrefabName.Focus(); return; }
                var prefab=CreatePrefab(NewPrefabName.Text.Trim(),new());
                var bounds=PrefabBounds(prefab);
                if (bounds.IsEmpty) throw new InvalidDataException("Select at least one visible object.");
                saved=PrefabLibrary.Store(prefab with { Origin=Foot(bounds).ToProject() });
                NewPrefabName.Clear();
            }
            preferredPrefab=saved?.Id;
            prefabCards=null;
            if (!library) MyAssets.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var categoryButton=Categories.Children.OfType<RadioButton>().First(b=>(string)b.Tag==PrefabLibrary.Category);
            if (categoryButton.IsChecked!=true) categoryButton.IsChecked=true;
            else if (AssetSearch.Text.Length>0) AssetSearch.Clear();
            else Filter();
            StatusText=saved==null ? "Removed from My Prefabs." : $"Saved {saved.Name} to My Prefabs.";
        }
        catch (Exception ex) when (PrefabLibrary.FileError(ex)) { StatusText=ex.Message; }
    }

    private static Vector3D Foot(Rect3D b) => new(b.X+b.SizeX/2,b.Y+b.SizeY/2,b.Z);

    private static Rect3D PrefabBounds(AssemblyPrefab prefab)
    {
        var bounds=Rect3D.Empty;
        foreach (var item in prefab.Objects.Where(o=>o.Visible))
            foreach (var part in LabGeometry.Parts(item))
                bounds.Union(new MatrixTransform3D(part.Transform).TransformBounds(part.Mesh.Bounds));
        return bounds;
    }

    private Model3DGroup PrefabModel(AssemblyPrefab prefab)
    {
        var model=new Model3DGroup();
        foreach (var item in prefab.Objects.Where(o=>o.Visible)) model.Children.Add(MakeModel(item,contact:false));
        foreach (var (decal,frame) in WorldDecal.Visible(prefab.Decals,prefab.Objects)) model.Children.Add(decal.Model(frame));
        model.Freeze();
        return model;
    }

    private BitmapSource RenderPrefab(AssemblyPrefab prefab)
    {
        var model=PrefabModel(prefab);
        var bounds=model.Bounds;
        var center=bounds.Location+new Vector3D(bounds.SizeX,bounds.SizeY,bounds.SizeZ)/2;
        var look=new Vector3D(1,1,-1);
        look.Normalize();
        var right=Vector3D.CrossProduct(look,new(0,0,1));
        right.Normalize();
        var up=Vector3D.CrossProduct(right,look);
        double Span(Vector3D axis)=>Math.Abs(axis.X)*bounds.SizeX+Math.Abs(axis.Y)*bounds.SizeY+Math.Abs(axis.Z)*bounds.SizeZ;
        var view=new Viewport3D { Camera=new OrthographicCamera(center-look*(5+bounds.SizeX+bounds.SizeY+bounds.SizeZ),
            look,up,1.08*Math.Max(Span(right),Span(up)*4/3)) };
        var geometry=new AssetGeometry();
        geometry.Model.Children.Add(model);
        view.Children.Add(new ModelVisual3D { Content=geometry.Model });
        view.Measure(new Size(400,300));
        view.Arrange(new Rect(0,0,400,300));
        var bitmap=new RenderTargetBitmap(400,300,96,96,PixelFormats.Pbgra32);
        bitmap.Render(view);
        bitmap.Freeze();
        return bitmap;
    }
}
