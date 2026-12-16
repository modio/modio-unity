using System;

namespace Modio.Mods
{
    [Flags]
    public enum CreditOptions
    {
        None                          = 0,
        ShowCredits                   = 1,
        OriginalOrPermittedAssets     = 2,
        AllowRedistributionWithCredit = 4,
        AllowPortingWithCredit        = 8,
        AllowPatchingNoCredit         = 16,
        AllowPatchingWithCredit       = 32,
        AllowPatchingWithPermission   = 64,
        AllowRepackageNoCredit        = 128,
        AllowRepackageWithCredit      = 256,
        AllowRepackageWithPermission  = 512,
        AllowUsersToResell            = 1024,
    }
}
