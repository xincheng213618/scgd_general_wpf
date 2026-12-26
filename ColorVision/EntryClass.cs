// // Copyright (c) Microsoft. All rights reserved.
// // Licensed under the MIT license. See LICENSE file in the project root for full license information.

using ColorVision.ToolPlugins.UpdateRelay;
using ColorVision.UI.Shell;
using ColorVision.UI.Desktop.Operations;
using log4net;
using log4net.Config;
using System;
using System.CodeDom.Compiler;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Media;

[assembly: XmlConfigurator(ConfigFile = "log4net.config", Watch = true)]
namespace ColorVision
{
    /// <summary>
    /// Main�����Ľ������ڳ���֮�У�Ϊ�˲�Ӱ��APP������������һ����
    /// </summary>
    public partial class App
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(App));

        private static Mutex mutex;

        [STAThread]
        [DebuggerNonUserCode]
        [GeneratedCode("PresentationBuildTasks", "4.0.0.0")]
        public static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == UpdateRelayForwarding.StartupArgument)
            {
                Environment.ExitCode = UpdateRelayForwarding.RunCommand(args);
                return;
            }

            args = WindowsApplicationRestartRegistration.CaptureAndRemoveRecoveryArguments(args);
            args = OperationsApplicationRestartController.WaitForEarlierProcessAndRemoveHandoffArguments(args);
            bool automaticRecoveryRegistered = WindowsApplicationRestartRegistration.TryRegister();
            bool directImage = StartupFileOpenPolicy.IsDirectImage(args);
            ProgramTimer.Start(collectStartupLog: !directImage);
            bool redirectLog = Environment.CurrentDirectory.Contains("C:\\Program Files");
            Task? viewerLog = null;
            if (directImage)
                viewerLog = Task.Run(() => InitializeLogging(args, automaticRecoveryRegistered, redirectLog));
            else
                InitializeLogging(args, automaticRecoveryRegistered, redirectLog);

            // A single shell input is equivalent to a positional file. Keep all other argument lists intact.
            string[] commandLine = directImage ? [args[^1]] : args;
            ArgumentParser.GetInstance().CommandLineArgs = commandLine;
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var rendering = new StartupRenderingMode(commandLine, AppContext.BaseDirectory);
            if (directImage)
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            else
                rendering.Apply();

            App app = new App { Rendering = rendering, ViewerLog = viewerLog };
            if (directImage)
                StartupRenderingMode.WarmUpViewer(app.Dispatcher);
            app.InitializeComponent();
            app.Run();
        }

        private static void InitializeLogging(string[] args, bool automaticRecoveryRegistered, bool redirectLog)
        {
            log.Debug("args" + string.Join(", ", args));
            if (!automaticRecoveryRegistered)
                log.Warn("Windows application failure restart could not be registered.");
            else if (WindowsApplicationRestartRegistration.RestartedAfterFailure)
                log.Warn("ColorVision was restarted by Windows after an earlier application failure.");

            if (redirectLog)
            {
                var fileAppender = (log4net.Appender.FileAppender)LogManager.GetRepository().GetAppenders().FirstOrDefault(a => a is log4net.Appender.FileAppender);
                if (fileAppender != null)
                {
                    fileAppender.File = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + "\\ColorVision\\Log\\";
                    fileAppender.ActivateOptions();
                }
            }
        }

    }
}
