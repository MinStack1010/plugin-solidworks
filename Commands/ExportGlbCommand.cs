using System;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using PluginSynode.Export;
using System.IO;

namespace PluginSynode
{
    public static class ExportGlbCommand
    {
        public static void Execute(SldWorks swApp)
        {
            try
            {
                if (swApp == null)
                {
                    return;
                }

                string outputPath = AskOutputPath(true);

                if (string.IsNullOrWhiteSpace(outputPath))
                {
                    return;
                }

                ExportOptions options = new ExportOptions
                {
                    // 1.0 = already meters
                    // 0.001 = millimeters to meters
                    // 0.0254 = inches to meters
                    // 0.3048 = feet to meters

                    UnitScale = 1f
                };

                var extractor = new SolidWorksGeometryExtractor(swApp);
                ExtractedScene solidWorksScene = extractor.ExtractActiveDocument();
                ExtractedScene gltfScene = CoordinateConverter.ConvertSolidWorksSceneToGltf(solidWorksScene, options);

                GltfSceneWriter.WriteGlb(gltfScene, outputPath);
                swApp.SendMsgToUser2(
                    $"GLB exported successfully:\n{outputPath}",
                    (int)swMessageBoxIcon_e.swMbInformation,
                    (int)swMessageBoxBtn_e.swMbOk
                );
            }
            catch (Exception ex)
            {
                swApp.SendMsgToUser2(
                    ex.Message,
                    (int)swMessageBoxIcon_e.swMbStop,
                    (int)swMessageBoxBtn_e.swMbOk
                );
            }
        }

        private static string AskOutputPath(bool isSavedPhysically)
        {
            if (isSavedPhysically)
            {
                using (var dialog = new SaveFileDialog())
                {
                    dialog.Title = "Export to GLB";
                    dialog.Filter = "GLB files (*.glb)|*.glb";
                    dialog.DefaultExt = "glb";
                    dialog.AddExtension = true;
                    dialog.OverwritePrompt = true;
                    dialog.FileName = "solidworks-export.glb";

                    DialogResult result = dialog.ShowDialog();

                    if (result != DialogResult.OK)
                    {
                        return null;
                    }

                    return dialog.FileName;
                }
            }
            else
            {
                return null;
            }
        }
    }
}
