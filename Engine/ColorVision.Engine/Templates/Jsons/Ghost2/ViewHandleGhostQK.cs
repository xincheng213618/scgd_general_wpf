#pragma warning disable CA1725,CS8604

using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Database;
using log4net;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.Jsons.Ghost2
{

    public class ViewHandleGhostQK : IResultHandleBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ViewHandleGhostQK));
        private static readonly object DebugMenuTag = new();

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.Ghost};
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "2.0") return false;
            return base.CanHandle1(result);
        }


        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var views = result.ViewResults?.ToSpecificViewResults<GhostView>();
            if (views?.Count != 1 || string.IsNullOrWhiteSpace(views[0].Result))
                throw new InvalidDataException($"鬼影结果 {result.Id} 缺少可导出的明细 JSON。");

            string json = views[0].Result;
            GhostView.ValidateResultJson(json, result.Id);

            AlgorithmSideDataFiles.Write(result, selectedPath, $"{result.Batch}{result.ResultType}.json",
                path => File.WriteAllText(path, json, Encoding.UTF8));
        }


        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null) return;

            GhostView? detail = result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var rows) && rows.Count == 1
                ? new GhostView(rows[0]) : null;
            result.SetResultFileCommands(detail?.ResultFileName, string.Format(Properties.Resources.SelectResultSetFormat, "2.0"),
                string.Format(Properties.Resources.OpenResultSetFormat, "2.0"));
            EnsureDebugMenu(result);

            if (detail != null && !string.IsNullOrWhiteSpace(detail.Result))
                result.ViewResults = new ObservableCollection<IViewResult> { detail };
        }

        private static void EnsureDebugMenu(ViewResultAlg result)
        {
            if (result.ContextMenu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag, DebugMenuTag))) return;
            result.ContextMenu.Items.Add(new MenuItem
            {
                Header = Properties.Resources.Debug,
                Tag = DebugMenuTag,
                Command = new RelayCommand(_ => DisplayAlgorithmManager.GetInstance().SetType(new DisplayAlgorithmParam
                {
                    Type = typeof(AlgorithmGhost2), ImageFilePath = result.FilePath,
                })),
            });
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);
            log.Info(result.FilePath);

            List<string> header = new() { "Analysis", "Bright", "Ghost" };
            List<string> bdHeader = new() { "GhostReslut.Analysis", "GhostReslut.Bright", "GhostReslut.Ghost" };

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                for (int i = 0; i < header.Count; i++)
                    gridView.Columns.Add(new GridViewColumn() { Header = header[i], DisplayMemberBinding = new Binding(bdHeader[i]) });
                ctx.ListView.ItemsSource = result.ViewResults;
            }
        }



    }
}
