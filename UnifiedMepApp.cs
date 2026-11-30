using System;
using System.IO;
using System.Reflection;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;

namespace UnifiedMepSuite
{
    public class UnifiedMepApp : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                string assemblyPath = Assembly.GetExecutingAssembly().Location;
                string iconDirectory = Path.GetDirectoryName(assemblyPath) ?? "";
                RibbonPanel panel = application.CreateRibbonPanel(Tab.AddIns, "MEP Alignment");

                var conduitsData = CreatePulldown(
                    "Conduits", "ConduitsSmall.png", "ConduitsLarge.png", iconDirectory);
                var pipesData = CreatePulldown(
                    "Pipes", "PipesSmall.png", "PipesLarge.png", iconDirectory);
                var ductsData = CreatePulldown(
                    "Ducts", "DuctsSmall.png", "DuctsLarge.png", iconDirectory);
                var menus = panel.AddStackedItems(conduitsData, pipesData, ductsData);

                var conduits = menus[0] as PulldownButton;
                var pipes = menus[1] as PulldownButton;
                var ducts = menus[2] as PulldownButton;
                if (conduits == null || pipes == null || ducts == null)
                    throw new InvalidOperationException("Could not create the MEP module pulldowns.");

                AddConduitTools(conduits, assemblyPath, iconDirectory);
                AddPipeTools(pipes, assemblyPath, iconDirectory);
                AddDuctTools(ducts, assemblyPath, iconDirectory);

                // Reapply parent icons after adding their children.
                ApplyPulldownIcon(conduits, conduitsData);
                ApplyPulldownIcon(pipes, pipesData);
                ApplyPulldownIcon(ducts, ductsData);

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("MEP Alignment", "Could not create the menu: " + ex.Message);
                return Result.Failed;
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            return Result.Succeeded;
        }

        private static PulldownButtonData CreatePulldown(
            string label,
            string smallIcon,
            string largeIcon,
            string iconDirectory)
        {
            var data = new PulldownButtonData(label + "Menu", label);
            data.ToolTip = label + " alignment tools.";
            SetPulldownIcons(data, iconDirectory, smallIcon, largeIcon);
            return data;
        }

        private static void AddConduitTools(PulldownButton menu, string assemblyPath, string iconDirectory)
        {
            AddButton(menu, "Align" + Environment.NewLine + "Conduits", assemblyPath,
                "PipeAligner.AlinearTuberiasCommand", "Aligns conduits and pipes relative to a reference segment.",
                iconDirectory, "PipeAligner.png");
            AddButton(menu, "Align Conduits" + Environment.NewLine + "(Axes)", assemblyPath,
                "GestorVistas.AlignConduits.AlignAxesConduitsCommand",
                "Aligns the axes of two conduits and optionally connects them.",
                iconDirectory, "AlignAxesconduit.png");
            AddButton(menu, "Conduit to" + Environment.NewLine + "Connector", assemblyPath,
                "AlignToConnector.AlinearConectorCommand", "Aligns a conduit to a family connector.",
                iconDirectory, "AlignToConnector.png");
            AddButton(menu, "Connector to" + Environment.NewLine + "Conduit", assemblyPath,
                "ConnectorToPipe.AlinearConectorATuberiaCommand",
                "Moves a family to align one of its connectors with a conduit.",
                iconDirectory, "AlignConnetorToConduit.png");
        }

        private static void AddPipeTools(PulldownButton menu, string assemblyPath, string iconDirectory)
        {
            AddButton(menu, "Align Pipes", assemblyPath,
                "SmartPipes.AlignCore.AlinearTuberiasCommandII",
                "Aligns pipes relative to a reference segment.", iconDirectory, "AlignPipes.png");
            AddButton(menu, "Align Pipes (Axes)", assemblyPath,
                "SmartPipes.AlignAxes.AlignAxesPipesCommand",
                "Aligns the axes of two pipes and optionally connects them.",
                iconDirectory, "AlignPipesAxes.png");
            AddButton(menu, "Pipe to Connector", assemblyPath,
                "SmartPipes.ToConnector.AlinearConectorCommandII",
                "Aligns a pipe to a family connector.", iconDirectory, "PipeToConnector.png");
            AddButton(menu, "Connector to Pipe", assemblyPath,
                "SmartPipes.ConnectorToPipe.AlinearConectorATuberiaCommandII",
                "Moves a family to align one of its connectors with a pipe.",
                iconDirectory, "ConnectorToPipe.png");
        }

        private static void AddDuctTools(PulldownButton menu, string assemblyPath, string iconDirectory)
        {
            AddButton(menu, "Align" + Environment.NewLine + "Ducts", assemblyPath,
                "DuctAligner.DuctAlignDuctsCommand",
                "Aligns rigid ducts relative to a reference rigid duct.", iconDirectory, "DuctsAlign.png");
            AddButton(menu, "Align Ducts (Axes)", assemblyPath,
                "GestorVistas.AlignDucts.AlignAxesDuctsCommand", "Aligns duct axes.",
                iconDirectory, "AlignAxesDucts.png");
            AddButton(menu, "Duct To Connector", assemblyPath,
                "DuctAligner.DuctAlignToConnectorCommand",
                "Aligns a rigid duct to an HVAC family connector.", iconDirectory, "ConnectorToduct.png");
            AddButton(menu, "Connector To Duct", assemblyPath,
                "DuctAligner.DuctConnectorToDuctCommand",
                "Moves a family so one of its HVAC connectors lands on a rigid duct axis.",
                iconDirectory, "Ducttoconnector.png");
        }

        private static void AddButton(
            PulldownButton menu,
            string label,
            string assemblyPath,
            string commandClass,
            string toolTip,
            string iconDirectory,
            string iconName)
        {
            var data = new PushButtonData(
                commandClass.Replace('.', '_') + "Button",
                label,
                assemblyPath,
                commandClass);
            data.ToolTip = toolTip;
            SetIcon(data, iconDirectory, iconName);
            menu.AddPushButton(data);
        }

        private static void ApplyPulldownIcon(PulldownButton menu, PulldownButtonData data)
        {
            menu.LargeImage = data.LargeImage;
            menu.Image = data.Image;
        }

        private static void SetIcon(ButtonData data, string directory, string fileName)
        {
            string path = Path.Combine(directory, fileName);
            if (!File.Exists(path)) return;

            BitmapImage image = LoadIcon(path);
            data.LargeImage = image;
            data.Image = image;
        }

        private static void SetPulldownIcons(
            ButtonData data,
            string directory,
            string smallIcon,
            string largeIcon)
        {
            data.Image = LoadIcon(Path.Combine(directory, smallIcon));
            data.LargeImage = LoadIcon(Path.Combine(directory, largeIcon));
        }

        private static BitmapImage LoadIcon(string path)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
    }
}
