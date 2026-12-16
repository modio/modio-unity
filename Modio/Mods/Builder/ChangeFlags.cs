using System;

namespace Modio.Mods.Builder
{
    [Flags]
    public enum ChangeFlags
    {
        None               = 0,
        Name               = 1 << 0,
        Summary            = 1 << 1,
        Description        = 1 << 2,
        Logo               = 1 << 3,
        Gallery            = 1 << 4,
        Tags               = 1 << 5,
        MetadataBlob       = 1 << 6,
        MetadataKvps       = 1 << 7,
        Visibility         = 1 << 8,
        MaturityOptions    = 1 << 9,
        CommunityOptions   = 1 << 10,
        Modfile            = 1 << 11,
        MonetizationConfig = 1 << 12,
        Dependencies       = 1 << 13,
        MonetizationTeam   = 1 << 14,
        NameId             = 1 << 15,
        Homepage           = 1 << 16,
        /// <remarks>Youtube and Sketchfab links.</remarks>
        MediaLinks         = 1 << 17,
        CreditOptions      = 1 << 18,

        AddFlags = Name
                   | Summary
                   | Description
                   | Logo
                   | Visibility
                   | MaturityOptions
                   | CommunityOptions
                   | MetadataBlob
                   | Tags
                   | NameId
                   | Homepage
                   | CreditOptions,
        EditFlags = Name
                    | Summary
                    | Description
                    | Logo
                    | Visibility
                    | MaturityOptions
                    | CommunityOptions
                    | MetadataBlob
                    | Tags
                    | MonetizationConfig
                    | NameId
                    | Homepage
                    | CreditOptions,
    }
}
