using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace PluginSynode
{
    [ComVisible(true)]
    [Guid("d2717311-4a25-4677-877a-fa8d5ec18c71")]
    [ProgId("PluginSolidWorks.SwAddin")]
    public class SwAddin : ISwAddin
    {
        private const int CommandGroupId = 1001;

        private SldWorks swApp;
        private int addinCookie;
        private ICommandManager commandManager;
        private ICommandGroup activeCommandGroup;
        private SynodeCommands synodeCommands;

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveAddinAssemblies;

            swApp = (SldWorks)ThisSW;
            addinCookie = Cookie;

            swApp.SetAddinCallbackInfo2(0, this, addinCookie);
            synodeCommands = new SynodeCommands(swApp);
            try
            {
                AddCommandManager();
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error("Could not initialize the Synode toolbar", ex);
                return false;
            }
        }

        public bool DisconnectFromSW()
        {
            try
            {
                if (commandManager != null)
                {
                    commandManager.RemoveCommandGroup2(CommandGroupId, false);
                }
            }
            catch
            {
                // Avoid crashing SOLIDWORKS during unload.
            }
            
            swApp = null;
            commandManager = null;
            activeCommandGroup = null;
            synodeCommands = null;

            return true;
        }

        [ComRegisterFunction]
        public static void Register(Type t)
        {
            using (var hklm = Registry.LocalMachine.CreateSubKey(
                @"SOFTWARE\SolidWorks\AddIns\" + t.GUID.ToString("B")))
            {
                hklm.SetValue(null, 1);
                hklm.SetValue("Title", "Synode Plugin");
                hklm.SetValue("Description", "SOLIDWORKS add-in for Synode.");
            }

            using (var hkcu = Registry.CurrentUser.CreateSubKey(
                @"Software\SolidWorks\AddInsStartup\" + t.GUID.ToString("B")))
            {
                hkcu.SetValue(null, 1);
            }
        }

        [ComUnregisterFunction]
        public static void Unregister(Type t)
        {
            string keyPath = $@"SOFTWARE\SolidWorks\AddIns\{{{t.GUID}}}";
            Registry.LocalMachine.DeleteSubKeyTree(keyPath, false);
        }

        public void OnExportGlbClicked()
        {
            if (synodeCommands != null && synodeCommands.IsBusy) return;
            ExportGlbCommand.Execute(swApp);
        }

        public int CanExportGlb()
        {
            return (synodeCommands == null || !synodeCommands.IsBusy) && IsSupportedDocument() ? 1 : 0;
        }

        public void OnLoginClicked()
        {
            bool wasLoggedIn = synodeCommands.IsLoggedIn;
            synodeCommands.ToggleLogin();
            if (wasLoggedIn != synodeCommands.IsLoggedIn) RefreshCommandManager();
        }

        public int CanLogin() { return synodeCommands != null && !synodeCommands.IsBusy ? 1 : 0; }

        public void OnUploadClicked()
        {
            bool wasLoggedIn = synodeCommands.IsLoggedIn;
            synodeCommands.Upload();
            if (wasLoggedIn != synodeCommands.IsLoggedIn) RefreshCommandManager();
        }

        public int CanUpload()
        {
            return synodeCommands != null && !synodeCommands.IsBusy && synodeCommands.IsLoggedIn
                && IsSupportedDocument() ? 1 : 0;
        }

        private bool IsSupportedDocument()
        {
            var model = swApp == null ? null : swApp.ActiveDoc as ModelDoc2;
            if (model == null) return false;
            int type = model.GetType();
            return type == (int)swDocumentTypes_e.swDocPART || type == (int)swDocumentTypes_e.swDocASSEMBLY;
        }

        private void RefreshCommandManager()
        {
            // Recreating an activated group leaves duplicate Synode menus in SOLIDWORKS.
            // Rename only the existing native menu item, preserving its command and icon.
            try
            {
                var frame = (IFrame)swApp.Frame();
                uint commandId = (uint)activeCommandGroup.CommandID[1];
                IntPtr menu = FindMenuContainingCommand(new IntPtr(frame.GetMenux64()), commandId);
                if (menu == IntPtr.Zero) throw new InvalidOperationException("Login menu item was not found.");
                string caption = synodeCommands.IsLoggedIn ? "Logout" : "Login";
                var item = new MenuItemInfo
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(MenuItemInfo)),
                    fMask = 0x40, // MIIM_STRING
                    dwTypeData = caption,
                    cch = (uint)caption.Length
                };
                if (!SetMenuItemInfo(menu, commandId, false, ref item))
                    throw new InvalidOperationException("Could not update the login menu item.");
                DrawMenuBar(new IntPtr(frame.GetHWndx64()));
            }
            catch (Exception ex) { Logger.Error("Could not rename the Synode login command", ex); }
        }

        private static IntPtr FindMenuContainingCommand(IntPtr menu, uint commandId)
        {
            if (menu == IntPtr.Zero) return IntPtr.Zero;
            int count = GetMenuItemCount(menu);
            for (int i = 0; i < count; i++)
            {
                if (GetMenuItemID(menu, i) == commandId) return menu;
                IntPtr found = FindMenuContainingCommand(GetSubMenu(menu, i), commandId);
                if (found != IntPtr.Zero) return found;
            }
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MenuItemInfo
        {
            public uint cbSize, fMask, fType, fState, wID;
            public IntPtr hSubMenu, hbmpChecked, hbmpUnchecked, dwItemData;
            [MarshalAs(UnmanagedType.LPWStr)] public string dwTypeData;
            public uint cch;
            public IntPtr hbmpItem;
        }

        [DllImport("user32.dll")] private static extern int GetMenuItemCount(IntPtr menu);
        [DllImport("user32.dll")] private static extern uint GetMenuItemID(IntPtr menu, int position);
        [DllImport("user32.dll")] private static extern IntPtr GetSubMenu(IntPtr menu, int position);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SetMenuItemInfoW")]
        private static extern bool SetMenuItemInfo(IntPtr menu, uint item, bool byPosition, ref MenuItemInfo info);
        [DllImport("user32.dll")] private static extern bool DrawMenuBar(IntPtr window);

        private void AddCommandManager()
        {
            commandManager = swApp.GetCommandManager(addinCookie);

            // Remove only this add-in's cached group; ignore its old command layout/icons.
            commandManager.RemoveCommandGroup2(CommandGroupId, false);
            bool loggedIn = synodeCommands.IsLoggedIn;
            int errors = 0;

            ICommandGroup cmdGroup = commandManager.CreateCommandGroup2(
                CommandGroupId,
                "Synode",
                "Export GLB and upload models to Synode",
                "Synode",
                -1,
                true,
                ref errors
            );
            if (cmdGroup == null) throw new InvalidOperationException("SolidWorks could not create the Synode command group (" + errors + ").");
            cmdGroup.SmallIconList = EnsureIcons(loggedIn, 20);
            cmdGroup.LargeIconList = EnsureIcons(loggedIn, 32);

            int menuToolbarOption =
                (int)swCommandItemType_e.swMenuItem |
                (int)swCommandItemType_e.swToolbarItem;

            cmdGroup.AddCommandItem2(
                "Export GLB",
                -1,
                "Export active SOLIDWORKS model to GLB",
                "Export GLB",
                0,
                "OnExportGlbClicked",
                "CanExportGlb",
                0,
                menuToolbarOption
            );

            cmdGroup.AddCommandItem2(loggedIn ? "Logout" : "Login", -1,
                loggedIn ? "Sign out of Synode." : "Sign in to Synode.",
                loggedIn ? "Logout" : "Login", 1, "OnLoginClicked", "CanLogin", 1, menuToolbarOption);

            cmdGroup.AddCommandItem2("Upload to Synode", -1,
                "Upload the active model to Synode Asset Library.", "Upload to Synode",
                2, "OnUploadClicked", "CanUpload", 2, menuToolbarOption);

            cmdGroup.HasToolbar = true;
            cmdGroup.HasMenu = true;
            cmdGroup.Activate();
            activeCommandGroup = cmdGroup;
        }

        private static string EnsureIcons(bool loggedIn, int size)
        {
            string folder = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "SynodeExporter", "SolidWorks", "icons");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "commands-" + size + (loggedIn ? "-logout" : "-login") + ".bmp");
            using (var bitmap = new Bitmap(size * 3, size))
            using (var graphics = Graphics.FromImage(bitmap))
            using (var pen = new Pen(Color.FromArgb(28, 100, 76), Math.Max(2, size / 12f)))
            using (var brush = new SolidBrush(Color.FromArgb(32, 164, 85)))
            {
                graphics.Clear(Color.White);
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                float scale = size / 32f;
                graphics.DrawRectangle(pen, 6 * scale, 7 * scale, 19 * scale, 18 * scale);
                graphics.DrawLine(pen, 6 * scale, 7 * scale, 15 * scale, 3 * scale);
                graphics.DrawLine(pen, 25 * scale, 7 * scale, 15 * scale, 3 * scale);
                graphics.DrawLine(pen, 15 * scale, 3 * scale, 15 * scale, 20 * scale);
                graphics.DrawString("G", new Font(FontFamily.GenericSansSerif, 9 * scale, FontStyle.Bold), brush,
                    size + 4 * scale, 7 * scale);
                graphics.DrawRectangle(pen, size + 17 * scale, 5 * scale, 9 * scale, 22 * scale);
                float arrowX = loggedIn ? size + 8 * scale : size + 10 * scale;
                graphics.DrawLine(pen, arrowX, 16 * scale, arrowX + 12 * scale, 16 * scale);
                float tipX = loggedIn ? arrowX : arrowX + 12 * scale;
                float baseX = loggedIn ? arrowX + 5 * scale : arrowX + 7 * scale;
                graphics.DrawLine(pen, tipX, 16 * scale, baseX, 11 * scale);
                graphics.DrawLine(pen, tipX, 16 * scale, baseX, 21 * scale);
                float offset = size * 2;
                graphics.DrawArc(pen, offset + 7 * scale, 8 * scale, 17 * scale, 14 * scale, 190, 240);
                graphics.DrawLine(pen, offset + 6 * scale, 21 * scale, offset + 25 * scale, 21 * scale);
                graphics.DrawLine(pen, offset + 16 * scale, 25 * scale, offset + 16 * scale, 12 * scale);
                graphics.DrawLine(pen, offset + 16 * scale, 12 * scale, offset + 12 * scale, 17 * scale);
                graphics.DrawLine(pen, offset + 16 * scale, 12 * scale, offset + 20 * scale, 17 * scale);
                bitmap.Save(path, ImageFormat.Bmp);
            }
            return path;
        }

        private static Assembly ResolveAddinAssemblies(object sender, ResolveEventArgs args)
        {
            string requestedName = new AssemblyName(args.Name).Name;

            string addinFolder = Path.GetDirectoryName(
                Assembly.GetExecutingAssembly().Location
            );

            string dllPath = Path.Combine(addinFolder, requestedName + ".dll");

            if (File.Exists(dllPath))
            {
                return Assembly.LoadFrom(dllPath);
            }

            return null;
        }
    }
}
