using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using PluginSynode.Synode;

namespace PluginSynode
{
    internal sealed class UploadSettingsForm : Form
    {
        private readonly TextBox _assetName;

        public UploadSettingsForm(string documentName, SynodeClient client)
        {
            Text = "Upload 3D Model to Synode";
            Font = SystemFonts.MessageBoxFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(460, 238);

            AddLabel("Current document:", 16, 20);
            AddReadOnly(documentName, 140, 16);
            AddLabel("Asset name:", 16, 60);
            _assetName = new TextBox { Left = 140, Top = 56, Width = 300, MaxLength = 200,
                Text = Path.GetFileNameWithoutExtension(documentName) };
            Controls.Add(_assetName);
            AddLabel("Workspace:", 16, 100);
            AddReadOnly(client.WorkspaceLabel, 140, 96);
            AddLabel("Export format:", 16, 140);
            AddReadOnly("GLB (geometry, colors and materials)", 140, 136);

            var upload = new Button { Text = "Upload", Left = 260, Top = 190, Width = 85 };
            var cancel = new Button { Text = "Cancel", Left = 355, Top = 190, Width = 85,
                DialogResult = DialogResult.Cancel };
            upload.Click += (sender, args) =>
            {
                if (AssetName.Length == 0)
                {
                    MessageBox.Show(this, "Enter an asset name.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _assetName.Focus();
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            AcceptButton = upload;
            CancelButton = cancel;
            Controls.Add(upload);
            Controls.Add(cancel);
        }

        public string AssetName { get { return SynodeClient.CleanAssetName(_assetName.Text); } }

        private void AddLabel(string value, int x, int y)
        {
            Controls.Add(new Label { Text = value, Left = x, Top = y, Width = 120, AutoSize = false });
        }

        private void AddReadOnly(string value, int x, int y)
        {
            Controls.Add(new TextBox { Text = value ?? string.Empty, Left = x, Top = y,
                Width = 300, ReadOnly = true, TabStop = false });
        }
    }
}
