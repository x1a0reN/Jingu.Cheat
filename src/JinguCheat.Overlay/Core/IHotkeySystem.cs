namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// 热键系统接口。
    /// 负责热键注册、按键检测、防重复触发。
    /// </summary>
    public interface IHotkeySystem
    {
        /// <summary>
        /// 初始化热键系统。具体来源由实现类决定（外部传入 KeyCode 或自行加载）。
        /// </summary>
        /// <returns>初始化是否成功</returns>
        bool Initialize();

        /// <summary>
        /// 检测切换热键是否在当前帧被按下。
        /// 仅在按下的单帧返回 true，持续按住不重复触发。
        /// </summary>
        /// <returns>热键是否在当前帧被按下</returns>
        bool IsTogglePressed();
    }
}
