using System;

namespace Novilune.Cli.Platform
{
    /// <summary>
    /// 実行中の OS に応じた <see cref="IOsHost"/> 実装を返すファクトリ。
    /// 将来的に WindowsHost / MacOsHost を追加する場合はここへ分岐を足す。
    /// </summary>
    internal static class HostFactory
    {
        public static IOsHost CreateCurrent()
        {
            if (OperatingSystem.IsLinux())
            {
                return new LinuxHost();
            }

            throw new PlatformNotSupportedException($"Novilune CLI OS host is currently implemented for Linux only (current: {Environment.OSVersion.Platform}).");
        }
    }
}
