// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>SMP management group identifiers (16-bit group number in the nmgr header).</summary>
    internal enum SmpGroup : ushort
    {
        /// <summary>OS group (0): MCUmgr parameters.</summary>
        Os = 0,
        /// <summary>Image group (1): slot listing.</summary>
        Image = 1,
        /// <summary>nanoFramework custom group (64): device-info command.</summary>
        NanoFramework = 64,
    }
}
