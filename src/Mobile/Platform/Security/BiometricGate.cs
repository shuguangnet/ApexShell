// src/Mobile/Platform/Security/BiometricGate.cs（新增，可选实现）
namespace ApexShell.Mobile.Platform.Security;

/// <summary>
/// 生物识别的平台实现。首版可整体不启用（<c>MauiProgram</c> 里传 <c>null</c>）。
/// <para>
/// **待实测 M6**：两个平台的 API 都标注为「需在真机核对」，本文只锁定契约与降级语义：
/// · iOS: <c>LocalAuthentication.LAContext.CanEvaluatePolicy(LAPolicy.DeviceOwnerAuthenticationWithBiometrics, out _)</c>
///   与 <c>EvaluatePolicy(...)</c>；失败码 <c>LAStatus.UserCancel</c>/<c>BiometryLockout</c> 分别映射 Denied/LockedOut。
/// · Android: <c>Android.Hardware.Biometrics.BiometricPrompt</c>（API 28+；minSdk 24 时必须先判
///   <c>Build.VERSION.SdkInt</c>，低于 28 返回 Unavailable）。
/// 若任一平台的绑定/回调不便，回退方案 = 首版不做生物识别（<c>IBiometricGate</c> 恒 Unavailable），
/// 不影响设备密钥与主密码路径。
/// </para>
/// </summary>
internal sealed partial class BiometricGate : IBiometricGate
{
    public partial Task<bool> IsAvailableAsync(CancellationToken cancellationToken);

    public partial Task<BiometricVerdict> AuthenticateAsync(string reason, CancellationToken cancellationToken);

    // 具体平台实现放在 Platforms/iOS/BiometricGate.ios.cs 与 Platforms/Android/BiometricGate.android.cs，
    // 由 MAUI 的多目标编译自动选择（条件编译或 partial 文件命名均可）。
}
