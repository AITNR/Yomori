using System;

namespace Yomori.Views
{
    public sealed partial class RdpView
    {
        // 独立窗口创建的是新视图，但沿用同一通道的手动输入锁。
        // 不复制布局锁；它只限制多画面里的缩略格。
        internal Action FollowManualInputLock(string? channelId, Action? beforeLock = null)
        {
            var vm = App.ViewModel;
            void Refresh()
            {
                var locked = vm.IsSurfaceInputLocked(channelId);
                if (locked == IsInputLocked) return;
                // 全屏时先释放键盘钩子已转发的按键，再锁住发送路径。
                if (locked) beforeLock?.Invoke();
                IsInputLocked = locked;
            }

            Refresh();
            vm.SurfaceRefreshRequested += Refresh;
            return () => vm.SurfaceRefreshRequested -= Refresh;
        }
    }
}
