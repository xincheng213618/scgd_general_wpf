#pragma warning disable CA1725

using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Database;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.Jsons.BinocularFusion
{
    public class ViewHandleBinocularFusion : IResultHandleBase
    {
        private static readonly object DebugMenuTag = new();

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.ARVR_BinocularFusion};

        private static bool IsFinite(BinocularFusionModel row) =>
            float.IsFinite(row.CrossMarkCenterX) && float.IsFinite(row.CrossMarkCenterY) &&
            float.IsFinite(row.XDegree) && float.IsFinite(row.YDegree) && float.IsFinite(row.ZDegree);

        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var rows = result.ViewResults?.ToSpecificViewResults<BinocularFusionModel>();
            if (rows is not { Count: > 0 } || !rows.All(IsFinite))
                throw new InvalidDataException($"双目融合结果 {result.Id} 缺少有效测量明细。");

            var csvBuilder = new StringBuilder();
            using (var writer = new StringWriter(csvBuilder, CultureInfo.InvariantCulture))
            using (var csv = new CsvHelper.CsvWriter(writer, CultureInfo.InvariantCulture))
            {
                string[] header = ["id", Properties.Resources.CenterPointX, Properties.Resources.CenterPointY, Properties.Resources.AxisX, Properties.Resources.AxisY, Properties.Resources.AxisZ];
                foreach (string column in header) csv.WriteField(column);
                csv.NextRecord();

                CultureInfo culture = CultureInfo.CurrentCulture;
                foreach (var row in rows)
                {
                    csv.WriteField(row.Id.ToString(culture));
                    csv.WriteField(row.CrossMarkCenterX.ToString(culture));
                    csv.WriteField(row.CrossMarkCenterY.ToString(culture));
                    csv.WriteField(row.XDegree.ToString(culture));
                    csv.WriteField(row.YDegree.ToString(culture));
                    csv.WriteField(row.ZDegree.ToString(culture));
                    csv.NextRecord();
                }
            }

            csvBuilder.AppendLine().AppendLine();
            Directory.CreateDirectory(selectedPath);
            string filePath = Path.Combine(selectedPath, $"{result.ResultType}.csv");
            File.AppendAllText(filePath, csvBuilder.ToString(), Encoding.UTF8);
        }

        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null) return;

            if (result.TryReadPersistedDetails(BinocularFusionDao.Instance, out var rows) && rows.Count > 0 && rows.TrueForAll(IsFinite))
                result.ViewResults = new ObservableCollection<IViewResult>(rows);

            if (!result.ContextMenu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag, DebugMenuTag)))
            {
                result.ContextMenu.Items.Add(new MenuItem
                {
                    Header = Properties.Resources.Debug,
                    Tag = DebugMenuTag,
                    Command = new RelayCommand(_ => DisplayAlgorithmManager.GetInstance().SetType(new DisplayAlgorithmParam { Type = typeof(AlgorithmBinocularFusion), ImageFilePath = result.FilePath })),
                });
            }
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);

            List<string> header = new() { Properties.Resources.CenterPointX, Properties.Resources.CenterPointY, "X Tilt (°)", "Y Tilt (°)", "Rotation" };
            List<string> bdHeader = new() { "CrossMarkCenterX", "CrossMarkCenterY", "XDegree" , "YDegree", "ZDegree" };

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
