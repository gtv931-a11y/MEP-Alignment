using System;
using System.IO;
using System.Reflection;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;

namespace SmartPipesSuite
{
    public class SmartPipesApp : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                string asmPath = Assembly.GetExecutingAssembly().Location;
                string dir = Path.GetDirectoryName(asmPath) ?? "";

                RibbonPanel panel = application.CreateRibbonPanel(Tab.AddIns, "Align Pipes");

                var pdData = new PulldownButtonData(
                    "SmartPipesMenu",
                    "Align Pipes");
                pdData.ToolTip = "3D MEP alignment tools.";
                SetIcon(pdData, Path.Combine(dir, "SmartPipes.png"));

                var pd = panel.AddItem(pdData) as PulldownButton;

                var btnPipes = new PushButtonData(
                    "AlignPipesBtn",
                    "Align Pipes",
                    asmPath,
                    "SmartPipes.AlignCore.AlinearTuberiasCommandII");
                btnPipes.ToolTip = "Aligns pipes relative to a reference segment.";
                SetIcon(btnPipes, Path.Combine(dir, "AlignPipes.png"));
                pd.AddPushButton(btnPipes);

                var btnAxes = new PushButtonData(
                    "AlignPipesAxesBtn",
                    "Align Pipes (Axes)",
                    asmPath,
                    "SmartPipes.AlignAxes.AlignAxesPipesCommand");
                btnAxes.ToolTip = "Aligns the axes of two pipes and optionally connects them.";
                SetIcon(btnAxes, Path.Combine(dir, "AlignPipesAxes.png"));
                pd.AddPushButton(btnAxes);

                var btnConn = new PushButtonData(
                    "AlignToConnectorBtn",
                    "Pipe to Connector",
                    asmPath,
                    "SmartPipes.ToConnector.AlinearConectorCommandII");
                btnConn.ToolTip = "Aligns a pipe to a family connector.";
                SetIcon(btnConn, Path.Combine(dir, "PipeToConnector.png"));
                pd.AddPushButton(btnConn);

                // Stretch no aparece en el ribbon: se usa solo desde la paleta (Enter / Space).

                var btnC2P = new PushButtonData(
                    "AlignConnectorToPipeBtn",
                    "Connector to Pipe",
                    asmPath,
                    "SmartPipes.ConnectorToPipe.AlinearConectorATuberiaCommandII");
                btnC2P.ToolTip = "Moves a family to align one of its connectors with a pipe.";
                string c2pIcon = Path.Combine(dir, "ConnectorToPipe.png");
                if (!File.Exists(c2pIcon)) c2pIcon = Path.Combine(dir, "PipeToConnector.png");
                SetIcon(btnC2P, c2pIcon);
                pd.AddPushButton(btnC2P);

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Align Pipes", "Could not create the menu: " + ex.Message);
                return Result.Failed;
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            return Result.Succeeded;
        }

        private static void SetIcon(ButtonData data, string pngPath)
        {
            if (!File.Exists(pngPath)) return;
            var img = new BitmapImage();
            img.BeginInit();
            img.UriSource = new Uri(pngPath, UriKind.Absolute);
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.EndInit();
            img.Freeze();
            data.LargeImage = img;
            data.Image = img;
        }
    }
}