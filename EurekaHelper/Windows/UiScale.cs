using Dalamud.Bindings.ImGui;

namespace EurekaHelper.Windows
{
    /// <summary>
    /// 寫死的設計像素依目前字級換算：值 × <c>ImGui.GetFontSize()</c> ÷ Dalamud 出廠字級（已含全域縮放，不再乘 GlobalScale）。
    /// 只在繪製期間呼叫；不用 ECommons <c>.Scale()</c>：ECommons 在本插件是給 Splatoon 用、延後才 Init，視窗不該依賴它的初始化順序。
    /// </summary>
    internal static class UiScale
    {
        // Dalamud 出廠字級（internal InterfaceManager.DefaultFontSizePx）；不用 UiBuilder.DefaultFontSizePx：那是使用者改過的字級，當分母會抵銷放大。
        private const float FactoryFontSizePx = 12f * 4f / 3f;

        public static float Px(float designPixels) => designPixels * ImGui.GetFontSize() / FactoryFontSizePx;
    }
}
