using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private static string EquipmentDirectory=>Path.Combine(StudioWorkspace.StateDirectory,"world-equipment");
    private readonly List<WorldAsset> customAssets=[];
    private Guid? confirmDelete;

    private WorldAsset CatalogEntry(LabObject item)=>new(item.Id.ToString("N"),item.Name,"Custom",
        geometry=>geometry.AddPreset(item,MakeModel(item))) {Preset=item};

    private void ReadEquipment()
    {
        if (!Directory.Exists(EquipmentDirectory)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(EquipmentDirectory,"*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file),"N",out var id)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<LabObject>(File.ReadAllText(file)) is {} item &&
                        item.Id==id && LabGeometry.Validate(item)==null)
                        customAssets.Add(CatalogEntry(item));
                    else StatusText="Skipped invalid equipment preset.";
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    StatusText="Could not read an equipment preset.";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText="Custom equipment folder unavailable.";
        }
    }

    private string UniqueName(string original)
    {
        string name=original;
        for (int n=2;customAssets.Any(x=>StringComparer.OrdinalIgnoreCase.Equals(x.Name,name));n++)
            name=original[..Math.Min(original.Length,54)]+" "+n;
        return name;
    }

    private bool StorePreset(LabObject item,bool delete=false)
    {
        if (item.Name.Length==0 || customAssets.Any(a=>a.Preset!.Id!=item.Id &&
            StringComparer.OrdinalIgnoreCase.Equals(a.Name,item.Name)))
        {
            StatusText="Enter a unique preset name.";
            return false;
        }
        try
        {
            Directory.CreateDirectory(EquipmentDirectory);
            string file=Path.Combine(EquipmentDirectory,item.Id.ToString("N")+".json");
            if (delete) File.Delete(file);
            else
            {
                string temp=file+".tmp";
                File.WriteAllText(temp,JsonSerializer.Serialize(item));
                File.Move(temp,file,true);
            }
            customAssets.RemoveAll(x=>x.Preset!.Id==item.Id);
            if (!delete) customAssets.Insert(0,CatalogEntry(item));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText="Could not update My Library.";
            return false;
        }
    }

    private void SaveCustom(object sender,RoutedEventArgs e)
    {
        if (Active is not {} item) return;
        var copy=item with {Id=Guid.NewGuid(),Name=UniqueName(item.Name),Position=new(),Rotation=new(),Visible=true,Locked=false};
        if (!StorePreset(copy)) return;
        if (!library) MyAssets.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var custom=Categories.Children.OfType<RadioButton>().First(b=>(string)b.Tag=="Custom");
        if (!custom.IsChecked.GetValueOrDefault()) custom.IsChecked=true;
        else if (AssetSearch.Text.Length>0) AssetSearch.Clear();
        else Filter();
        StatusText=$"Saved {copy.Name} to My Library · Custom";
        StudioMotion.Reveal(Detail,200);
    }

    private void ManagePreset(object sender,RoutedEventArgs e)
    {
        if (Tiles.SelectedItem is PrefabCard) { ManagePrefab(sender,e); return; }
        if (Tiles.SelectedItem is not WorldAsset {Preset:{} item} asset) return;
        bool delete=sender==DeletePreset;
        if (delete && confirmDelete!=item.Id)
        {
            confirmDelete=item.Id;
            DeletePreset.Content="Confirm";
            StatusText="Click Confirm to remove the preset. Scene objects are kept.";
            return;
        }
        if (sender==CopyPreset) item=item with {Id=Guid.NewGuid(),Name=UniqueName(item.Name)};
        if (sender==RenamePreset) item=item with {Name=PresetName.Text.Trim()};
        if (!StorePreset(item,delete)) return;
        if (delete)
        {
            favorites.Remove(asset.Id);
            recent.Remove(asset.Id);
            SavePreferences();
        }
        Filter();
        StatusText=delete ? "Removed from My Library" : "My Library updated";
    }

    private void ResetCustom(object sender,RoutedEventArgs e)
    {
        if (Active is not {} item) return;
        EditOne(item with {Parameters=null,Finishes=null,Colors=new(),Scale=new(1,1,1)},"Stock dimensions and finish restored · markers kept");
    }
}
