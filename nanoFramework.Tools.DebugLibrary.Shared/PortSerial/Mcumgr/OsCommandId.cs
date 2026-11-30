// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>Command IDs for the <see cref="SmpGroup.Os"/> group.</summary>
    internal enum OsCommandId : byte
    {
        /// <summary>Resets (reboots) the device.</summary>
        Reset = 5,
        /// <summary>Reports the device's MCUmgr transport buffer size and count.</summary>
        McumgrParameters = 6,
    }
}
