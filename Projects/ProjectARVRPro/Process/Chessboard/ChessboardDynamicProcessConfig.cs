namespace ProjectARVRPro.Process.Chessboard
{
    // Historical dynamic steps used a percent label without scaling the contrast.
    public class ChessboardDynamicProcessConfig : ChessboardProcessConfig
    {
        public ChessboardDynamicProcessConfig() => Unit = "%";
    }
}
