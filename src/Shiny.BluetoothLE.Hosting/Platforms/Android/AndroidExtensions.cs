using System;
using Android.Bluetooth;


namespace Shiny.BluetoothLE.Hosting
{
    public static class AndroidExtensions
    {
        // mapped member by member: this used to parse the name, and Android has no InsufficientResources member, so
        // answering a request with it threw - after the write path had already marked the request as answered
        public static GattStatus ToNative(this GattState status) => status switch
        {
            GattState.Success => GattStatus.Success,
            GattState.ReadNotPermitted => GattStatus.ReadNotPermitted,
            GattState.WriteNotPermitted => GattStatus.WriteNotPermitted,
            GattState.InsufficientAuthentication => GattStatus.InsufficientAuthentication,
            GattState.RequestNotSupported => GattStatus.RequestNotSupported,
            GattState.InvalidOffset => GattStatus.InvalidOffset,
            GattState.InvalidAttributeLength => GattStatus.InvalidAttributeLength,
            GattState.InsufficientEncryption => GattStatus.InsufficientEncryption,
            GattState.InsufficientResources => GattStatus.ConnectionCongested,
            _ => GattStatus.Failure
        };
    }
}
