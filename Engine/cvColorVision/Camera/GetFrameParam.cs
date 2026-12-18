#pragma warning disable
using System.Collections.Generic;

namespace cvColorVision
{
    public class ChannelParam
    {
        //曝光时间，单位毫秒
        public float exp { set; get; }
        //滤色轮端口
        public int cfwport { set; get; }
        //滤色片类型
        public ImageChannelType channelType { set; get; }
        //文件名
        public string fileName;
    }

    public class GetFrameParam
    {
        //滤色片数量
        public int channelCount { set; get; }
        //测量次数
        public int measureCount { set; get; }
        //ob
        public int ob { set; get; }
        public int obR { set; get; }
        public int obT { set; get; }
        public int obB { set; get; }
        //startBurst
        public uint startBurst { set; get; }
        //endBurst
        public uint endBurst { set; get; }
        public uint posBurst { set; get; }
        //测量标题名称
        public string title { set; get; }
        //自动曝光标识
        public bool autoExpFlag { set; get; }
        //滤色片通道
        public List<ChannelParam> channels;

        // An empty list requests packed RAW.
        public object[] calibrationlist;

        public GetFrameParam()
        {
            channels = new List<ChannelParam>();
        }
    }
}
