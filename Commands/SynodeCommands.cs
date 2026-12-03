using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using PluginSynode.Export;
using PluginSynode.Synode;

namespace PluginSynode
{
    internal sealed class SynodeCommands
    {
        private readonly SldWorks _app;
        private SynodeClient _client;
        private bool _busy;

        public SynodeCommands(SldWorks app) { _app = app; }

        public bool IsLoggedIn
        {
            get { return Client.IsLoggedIn; }
        }

        public bool IsBusy { get { return _busy; } }

        private SynodeClient Client
        {
            get
            {
                SynodeSettings settings = SynodeSettings.Load();
                if (_client == null || _client.Settings.Key != settings.Key)
                    _client = new SynodeClient(settings);
                return _client;
            }
        }

        public void ToggleLogin()
        {
            if (_busy) return;
            _busy = true;
            bool loggingOut = false;
            try
            {
                SynodeClient client = Client;
                loggingOut = client.IsLoggedIn;
                if (loggingOut)
                {
                    client.Logout();
                    MessageBox.Show(Owner, "You have successfully signed out of Synode.",
                        "Logout Successful", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                ProgressForm.Run(null, "Signing in to Synode", "Connecting to Synode...",
                    (progress, cancel) => client.CheckServer(cancel));
                using (OAuthLogin flow = client.StartLogin())
                {
                    Logger.Info("Synode login authorize URL: " + flow.AuthorizeUrl);
                    Process.Start(new ProcessStartInfo(flow.AuthorizeUrl) { UseShellExecute = true });
                    ProgressForm.Run(null, "Signing in to Synode", "Complete sign in in your browser...",
                        (progress, cancel) => client.CompleteLogin(flow, cancel));
                }
                if (!string.IsNullOrEmpty(client.StorageWarning))
                    MessageBox.Show(Owner, client.StorageWarning, "Synode", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                MessageBox.Show(Owner, "You have successfully signed in to Synode.",
                    "Login Successful", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn((loggingOut ? "Logout" : "Login") + " failed: " + ex.GetType().Name + ": " + ex.Message);
                MessageBox.Show(Owner, loggingOut
                        ? "Unable to sign out of Synode. Please try again."
                        : "Unable to sign in to Synode. Please try again.",
                    loggingOut ? "Logout Failed" : "Login Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { _busy = false; }
        }

        public void Upload()
        {
            if (_busy) return;
            _busy = true;
            string tempPath = null;
            string thumbnailPath = null;
            try
            {
                SynodeClient client = Client;
                if (!client.IsLoggedIn)
                    throw new AuthException("Sign in to Synode before uploading.");
                ModelDoc2 model = _app.ActiveDoc as ModelDoc2;
                if (model == null)
                    throw new SynodeException("Open a SolidWorks part or assembly before uploading.");
                int type = model.GetType();
                if (type != (int)swDocumentTypes_e.swDocPART && type != (int)swDocumentTypes_e.swDocASSEMBLY)
                    throw new SynodeException("Only SolidWorks parts and assemblies can be uploaded.");
                string documentName = model.GetTitle();
                using (var dialog = new UploadSettingsForm(documentName, client))
                {
                    if (dialog.ShowDialog() != DialogResult.OK) return;
                    string assetName = dialog.AssetName;
                    // Network validation runs off the SolidWorks COM thread.
                    ProgressForm.Run(null, "Uploading 3D Model to Synode", "Validating session...",
                        (progress, cancel) => client.Me(cancel));
                    tempPath = Path.Combine(Path.GetTempPath(), "synode-solidworks-" + Guid.NewGuid().ToString("N") + ".glb");
                    string path = tempPath;
                    // Like the Fusion add-in, only the GLB is uploaded by default: Synode Projects generates the
                    // thumbnail when the asset is first opened (EditAssetDialog.onModelLoaded). The viewport
                    // capture + PUT /plugin-api/assets/{id}/thumbnail path is kept behind "upload_thumbnail".
                    bool uploadThumbnail = client.Settings.UploadThumbnail;
                    if (uploadThumbnail)
                        thumbnailPath = Path.ChangeExtension(path, ".png");
                    string pngPath = thumbnailPath;
                    SynodeUploadResult result = ProgressForm.RunStaged(null,
                        "Uploading 3D Model to Synode", "Preparing model...", "Upload completed successfully.",
                        (progress, cancel) =>
                        {
                            cancel.ThrowIfCancellationRequested();
                            if (uploadThumbnail)
                            {
                                progress(-1, "Generating thumbnail...");
                                CaptureThumbnail(model, pngPath);
                            }
                            progress(-1, "Exporting 3D model...");
                            var scene = new SolidWorksGeometryExtractor(_app).ExtractActiveDocument();
                            var gltf = CoordinateConverter.ConvertSolidWorksSceneToGltf(scene,
                                new ExportOptions { UnitScale = 1f });
                            GltfSceneWriter.WriteGlb(gltf, path);
                            progress(-1, "Processing GLB file...");
                            SynodeClient.CheckGlbFile(path);
                            cancel.ThrowIfCancellationRequested();
                        },
                        (progress, cancel) =>
                        {
                            var uploaded = client.UploadGlb(path, assetName, progress, cancel);
                            if (uploadThumbnail)
                            {
                                progress(-1, "Uploading thumbnail...");
                                try { client.UploadThumbnail(uploaded.AssetId, pngPath, cancel); }
                                catch (Exception ex) when (!(ex is OperationCanceledException))
                                {
                                    // Best effort: the asset exists and Synode regenerates the thumbnail on first open.
                                    Logger.Warn("Synode thumbnail upload failed: " + ex.GetType().Name + ": " + ex.Message);
                                }
                            }
                            return uploaded;
                        });
                    using (var success = new UploadSuccessForm(result.Name))
                    {
                        if (success.ShowDialog(Owner) == DialogResult.Yes)
                        {
                            string url = client.WebUrl.TrimEnd('/') + "/" + client.Settings.Locale +
                                SynodeClient.AssetLibraryPath;
                            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                            catch (Exception ex)
                            {
                                Logger.Warn("Could not open Synode Asset Library: " + ex.GetType().Name);
                                MessageBox.Show(Owner, "The asset was uploaded, but the browser could not be opened.",
                                    "Open Asset Library", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ShowError("Upload Failed", ex); }
            finally
            {
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                if (thumbnailPath != null)
                {
                    try { File.Delete(thumbnailPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                _busy = false;
            }
        }

        /// <summary>Captures the active SolidWorks viewport as a 512x512 PNG (only used when "upload_thumbnail" is on).</summary>
        private static void CaptureThumbnail(ModelDoc2 model, string pngPath)
        {
            string bmpPath = Path.ChangeExtension(pngPath, ".bmp");
            try
            {
                if (!model.SaveBMP(bmpPath, 512, 512))
                    throw new SynodeException("SolidWorks could not capture a model thumbnail. Check the active viewport and try again.");
                using (var bitmap = new Bitmap(bmpPath))
                    bitmap.Save(pngPath, ImageFormat.Png);
            }
            finally { if (File.Exists(bmpPath)) File.Delete(bmpPath); }
        }

        private static void ShowError(string action, Exception ex)
        {
            Logger.Warn(action + " failed: " + ex.GetType().Name + ": " + ex.Message);
            MessageBox.Show(Owner, ex is SynodeException ? ex.Message : "Unable to upload to Synode. Please try again.",
                action, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private static IWin32Window Owner { get { return new WindowOwner(Process.GetCurrentProcess().MainWindowHandle); } }

        private sealed class WindowOwner : IWin32Window
        {
            public WindowOwner(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; private set; }
        }

        private sealed class UploadSuccessForm : Form
        {
            public UploadSuccessForm(string modelName)
            {
                Text = "Upload Successful";
                Font = SystemFonts.MessageBoxFont;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                StartPosition = FormStartPosition.CenterParent;
                ShowInTaskbar = false;
                MaximizeBox = false;
                MinimizeBox = false;
                ClientSize = new Size(470, 175);
                Controls.Add(new PictureBox { Image = SystemIcons.Information.ToBitmap(), Left = 18, Top = 22,
                    Width = 32, Height = 32, SizeMode = PictureBoxSizeMode.StretchImage });
                Controls.Add(new Label { Text = "Your 3D model has been successfully uploaded to the Synode Asset Library.",
                    Left = 62, Top = 20, Width = 390, Height = 42 });
                Controls.Add(new Label { Text = "Model name: " + modelName, Left = 62, Top = 72,
                    Width = 390, Height = 34, AutoEllipsis = true });
                var open = new Button { Text = "Open Asset Library", Left = 244, Top = 128, Width = 130,
                    Height = 30, BackColor = Color.FromArgb(0x25, 0x63, 0xEB), ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat, DialogResult = DialogResult.Yes };
                var close = new Button { Text = "Close", Left = 384, Top = 128, Width = 70,
                    Height = 30, DialogResult = DialogResult.Cancel };
                Controls.Add(open);
                Controls.Add(close);
                AcceptButton = open;
                CancelButton = close;
            }
        }
    }
}
