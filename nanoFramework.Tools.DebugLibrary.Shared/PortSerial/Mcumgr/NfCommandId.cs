// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>Command IDs for the <see cref="SmpGroup.NanoFramework"/> custom group.</summary>
    internal enum NfCommandId : byte
    {
        /// <summary>Erase the deployment partition (its secondary slot, which is the one that can be erased through SMP).</summary>
        DeploymentErase = 2,
        /// <summary>Query nanoFramework runtime information (target, CLR version, OEM, MCUboot presence).</summary>
        DeviceInfo = 5,
    }
}
