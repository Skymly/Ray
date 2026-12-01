namespace Ray.Core

open System
open System.Security.Cryptography
open System.Text

module UserSecrets =
    let private entropy purpose = Encoding.UTF8.GetBytes("Ray/" + purpose)

    let protect purpose data =
        if not (OperatingSystem.IsWindows()) then
            raise (PlatformNotSupportedException("受保护的任务凭据需要 Windows。"))

        ProtectedData.Protect(data, entropy purpose, DataProtectionScope.CurrentUser)

    let unprotect purpose data =
        if not (OperatingSystem.IsWindows()) then
            raise (PlatformNotSupportedException("受保护的任务凭据需要 Windows。"))

        ProtectedData.Unprotect(data, entropy purpose, DataProtectionScope.CurrentUser)
