using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;
using SkiaSharp;

namespace UnityExtractorApp;

public partial class MainPage : ContentPage
{
    public MainPage() { InitializeComponent(); }

    private async void OnPickFileClicked(object sender, EventArgs e)
    {
        try
        {
            var result = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Выберите архив (.apk, .xapk, .apks, .zip)" });
            if (result == null) return;

            PickFileBtn.IsEnabled = false;
            LoadingSpinner.IsVisible = true;
            LoadingSpinner.IsRunning = true;
            StatusLabel.Text = $"Обработка {result.FileName}...\nНе закрывайте приложение.";

            var (zipPath, summary) = await Task.Run(() => ProcessArchive(result.FullPath, result.FileName));

            if (zipPath != null)
            {
                StatusLabel.Text = summary;
                await Share.Default.RequestAsync(new ShareFileRequest { Title = "Сохранить Extracted_Game_Assets.zip", File = new ShareFile(zipPath) });
            }
            else StatusLabel.Text = "Ресурсы Unity не найдены в выбранном архиве.";
        }
        catch (Exception ex) { StatusLabel.Text = $"Ошибка: {ex.Message}"; }
        finally { PickFileBtn.IsEnabled = true; LoadingSpinner.IsVisible = false; LoadingSpinner.IsRunning = false; }
    }

    private (string? zipPath, string summary) ProcessArchive(string inputPath, string fileName)
    {
        string workDir = Path.Combine(FileSystem.CacheDirectory, "UnityExtractWork");
        string mergedDir = Path.Combine(workDir, "merged");
        string outputDir = Path.Combine(workDir, "output");

        if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
        Directory.CreateDirectory(mergedDir);
        Directory.CreateDirectory(outputDir);

        string imgDir = Directory.CreateDirectory(Path.Combine(outputDir, "Images_PNG")).FullName;
        string modelDir = Directory.CreateDirectory(Path.Combine(outputDir, "3D_Models_OBJ")).FullName;
        string audioDir = Directory.CreateDirectory(Path.Combine(outputDir, "Audio_and_Music")).FullName;
        string textDir = Directory.CreateDirectory(Path.Combine(outputDir, "Configs_and_Text")).FullName;

        if (fileName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            ZipFile.ExtractToDirectory(inputPath, mergedDir, true);
        else
        {
            string unpackedDir = Path.Combine(workDir, "unpacked");
            ZipFile.ExtractToDirectory(inputPath, unpackedDir, true);
            foreach (var innerApk in Directory.GetFiles(unpackedDir, "*.apk", SearchOption.AllDirectories))
                try { ZipFile.ExtractToDirectory(innerApk, mergedDir, true); } catch { }
        }

        var manager = new AssetsManager();
        using var tpkStream = FileSystem.OpenAppPackageFileAsync("classdata.tpk").Result;
        manager.LoadClassPackage(tpkStream);

        int countImg = 0, countModel = 0, countAudio = 0, countText = 0;
        var assetFiles = Directory.GetFiles(mergedDir, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".assets") || Path.GetFileName(f).StartsWith("level") || f.EndsWith(".bundle") || f.EndsWith(".unity3d"));

        foreach (var assetPath in assetFiles)
        {
            try
            {
                var afileInst = manager.LoadAssetsFile(assetPath, false);
                manager.LoadClassDatabaseFromPackage(afileInst.file.Metadata.UnityVersion);
                foreach (var info in afileInst.file.AssetInfos)
                {
                    try
                    {
                        var typeId = (AssetClassID)info.TypeId;
                        var baseField = manager.GetBaseField(afileInst, info);
                        string name = string.Concat((baseField["m_Name"]?.AsString ?? $"asset_{info.PathId}").Split(Path.GetInvalidFileNameChars()));

                        if (typeId == AssetClassID.Texture2D)
                        {
                            var texFile = TextureFile.ReadTextureFile(baseField);
                            texFile.FillPictureData(afileInst);
                            byte[] bgraData = texFile.DecodeTextureRaw(texFile.pictureData);
                            if (bgraData != null && bgraData.Length > 0 && texFile.m_Width > 0 && texFile.m_Height > 0)
                            {
                                using var bitmap = new SKBitmap(texFile.m_Width, texFile.m_Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                                Marshal.Copy(bgraData, 0, bitmap.GetPixels(), bgraData.Length);
                                using var image = SKImage.FromBitmap(bitmap);
                                using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                                using var fs = File.OpenWrite(Path.Combine(imgDir, $"{name}_{info.PathId}.png"));
                                encoded.SaveTo(fs);
                                countImg++;
                            }
                        }
                        else if (typeId == AssetClassID.TextAsset)
                        {
                            File.WriteAllBytes(Path.Combine(textDir, $"{name}_{info.PathId}.txt"), baseField["m_Script"].AsByteArray);
                            countText++;
                        }
                        else if (typeId == AssetClassID.AudioClip)
                        {
                            var res = baseField["m_Resource"];
                            string resPath = Path.Combine(Path.GetDirectoryName(assetPath)!, Path.GetFileName(res["m_Source"].AsString));
                            long offset = res["m_Offset"].AsLong, size = res["m_Size"].AsLong;
                            if (File.Exists(resPath) && size > 0)
                            {
                                using var fs = File.OpenRead(resPath);
                                fs.Seek(offset, SeekOrigin.Begin);
                                byte[] audioBytes = new byte[size];
                                fs.ReadExactly(audioBytes);
                                File.WriteAllBytes(Path.Combine(audioDir, $"{name}_{info.PathId}.fsb"), audioBytes);
                                countAudio++;
                            }
                        }
                        else if (typeId == AssetClassID.Mesh)
                        {
                            string objText = ExportSimpleObj(baseField, name);
                            if (!string.IsNullOrEmpty(objText))
                            {
                                File.WriteAllText(Path.Combine(modelDir, $"{name}_{info.PathId}.obj"), objText);
                                countModel++;
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        if (countImg + countModel + countAudio + countText == 0) return (null, "");
        string finalZip = Path.Combine(FileSystem.CacheDirectory, "Extracted_Game_Assets.zip");
        if (File.Exists(finalZip)) File.Delete(finalZip);
        ZipFile.CreateFromDirectory(outputDir, finalZip);
        return (finalZip, $"Готово! Извлечено:\nКартинок: {countImg} | 3D: {countModel}\nАудио: {countAudio} | Текстов: {countText}");
    }

    private string ExportSimpleObj(AssetTypeValueField meshField, string meshName)
    {
        try
        {
            var vertexData = meshField["m_VertexData"];
            int vertexCount = vertexData["m_VertexCount"].AsInt;
            byte[] dataSize = vertexData["m_DataSize"].AsByteArray;
            byte[] indexBuffer = meshField["m_IndexBuffer"].AsByteArray;
            if (vertexCount == 0 || dataSize.Length == 0 || indexBuffer.Length == 0) return "";
            int stride = dataSize.Length / vertexCount;
            if (stride < 12) return "";
            var sb = new StringBuilder();
            sb.AppendLine($"o {meshName}");
            for (int i = 0; i < vertexCount; i++)
            {
                int offset = i * stride;
                sb.AppendLine($"v {-BitConverter.ToSingle(dataSize, offset):F6} {BitConverter.ToSingle(dataSize, offset + 4):F6} {BitConverter.ToSingle(dataSize, offset + 8):F6}");
            }
            for (int i = 0; i + 5 < indexBuffer.Length; i += 6)
                sb.AppendLine($"f {BitConverter.ToUInt16(indexBuffer, i) + 1} {BitConverter.ToUInt16(indexBuffer, i + 4) + 1} {BitConverter.ToUInt16(indexBuffer, i + 2) + 1}");
            return sb.ToString();
        }
        catch { return ""; }
    }
}
