using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BiliXbox.Services
{
    // Test builds ("dv84 rpu"): Media Foundation access to the media type behind
    // a MediaStreamSource. FFmpegInteropX does not expose its stream descriptor,
    // so the Dolby Vision attributes are set on the native type instead: the
    // system HEVC decoder is asked to forward every RPU (NAL 62) and the renderer
    // to load the effect that lists the given profile. Setting them does not
    // prove that the effect ran.
    // GUIDs and method order: Windows SDK 10.0.19041 mfapi.h, mfidl.h, mfobjects.h.
    internal static class DolbyVisionRendererTags
    {
        private static Guid ExtensionProfile = new Guid("8437D4B9-D448-4FCD-9B6B-839BF96C7798");
        private static Guid ForwardCustomNalu = new Guid("ED336EFD-244F-428D-9153-28F399458890");
        private static Guid ForwardDecodeOrder = new Guid("F13BBE3C-36D4-410A-B985-7A951A1E6294");
        private static Guid UseMaxResolution = new Guid("4C547C24-AF9A-4F38-96AD-978773CF53E7");
        private static Guid TransferFunction = new Guid("5FB0FCE9-BE5C-4935-A811-EC838F8EED93");
        private static Guid MediaSourceService = new Guid("F09992F7-9FBA-4C4A-A37F-8C47B4E1DFE7");
        private static Guid RendererEffectCategory = new Guid("145CD8B4-92F4-4B23-8AE7-E0DF06C2DA95");
        private static Guid EffectProfiles = new Guid("62C56928-9A4E-443B-B9DC-CAC830C24100");
        private static Guid MediaSourceInterface = new Guid("279A808D-AEC7-40C8-9C6B-A6B492C78A66");
        private const int RpuNalType = 62;
        // MFT_ENUM_FLAG_ALL | MFT_ENUM_FLAG_SORTANDFILTER
        private const uint EnumerateAllSorted = 0x7F;

        // Tags the first stream of the source; returns the values read back
        // from a newly created presentation descriptor, i.e. what playback gets.
        internal static string Apply(object mediaSource, string profile)
        {
            var type = VideoType(mediaSource);
            Check(type.SetString(ref ExtensionProfile, profile));
            Check(type.SetUINT32(ref ForwardCustomNalu, RpuNalType));
            Check(type.SetUINT32(ref ForwardDecodeOrder, 1));
            Check(type.SetUINT32(ref UseMaxResolution, 1));
            return Describe(mediaSource, out bool complete) + " complete=" + complete;
        }

        internal static string Describe(object mediaSource, out bool complete)
        {
            var type = VideoType(mediaSource);
            string profile = null;
            if (type.GetAllocatedString(ref ExtensionProfile, out IntPtr text, out _) >= 0 && text != IntPtr.Zero)
            { profile = Marshal.PtrToStringUni(text); Marshal.FreeCoTaskMem(text); }
            bool nal = type.GetUINT32(ref ForwardCustomNalu, out int nalType) >= 0;
            bool order = type.GetUINT32(ref ForwardDecodeOrder, out int decodeOrder) >= 0;
            bool max = type.GetUINT32(ref UseMaxResolution, out int maxResolution) >= 0;
            bool transfer = type.GetUINT32(ref TransferFunction, out int transferValue) >= 0;
            complete = !string.IsNullOrEmpty(profile) && nal && nalType == RpuNalType && order && decodeOrder == 1 && max && maxResolution == 1;
            return "profile=" + (profile ?? "-") + " forwardNalu=" + (nal ? nalType.ToString() : "-")
                + " decodeOrder=" + (order ? decodeOrder.ToString() : "-") + " maxResolution=" + (max ? maxResolution.ToString() : "-")
                + " mfTransfer=" + (transfer ? transferValue.ToString() : "-");
        }

        internal static string Describe(IDictionary<Guid, object> properties)
        {
            string Read(Guid key) => properties.TryGetValue(key, out object value) && value != null ? value.ToString() : "-";
            return "profile=" + Read(ExtensionProfile) + " forwardNalu=" + Read(ForwardCustomNalu) + " mfTransfer=" + Read(TransferFunction);
        }

        private static IMFAttributes VideoType(object mediaSource)
        {
            Check(((IMFGetService)mediaSource).GetService(ref MediaSourceService, ref MediaSourceInterface, out object service));
            Check(((IMFMediaSource)service).CreatePresentationDescriptor(out IMFPresentationDescriptor presentation));
            Check(presentation.GetStreamDescriptorCount(out int count));
            if (count != 1) throw new InvalidOperationException("Expected one stream, found " + count);
            Check(presentation.GetStreamDescriptorByIndex(0, out _, out IMFStreamDescriptor stream));
            Check(stream.GetMediaTypeHandler(out IMFMediaTypeHandler handler));
            Check(handler.GetCurrentMediaType(out object type));
            return (IMFAttributes)type;
        }

        // Profiles listed by the system's video renderer effects.
        internal static IReadOnlyList<string> ListEffectProfiles(out int effects)
        {
            var result = new List<string>();
            effects = 0;
            Check(MFTEnumEx(RendererEffectCategory, EnumerateAllSorted, IntPtr.Zero, IntPtr.Zero, out IntPtr list, out effects));
            try
            {
                for (int index = 0; index < effects; ++index)
                {
                    IntPtr item = Marshal.ReadIntPtr(list, index * IntPtr.Size);
                    IntPtr value = Marshal.AllocCoTaskMem(24);
                    try
                    {
                        for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(value, i, 0);
                        var attributes = (IMFAttributes)Marshal.GetObjectForIUnknown(item);
                        // VT_VECTOR | VT_LPWSTR: element count, then the string array.
                        if (attributes.GetItem(ref EffectProfiles, value) < 0 || Marshal.ReadInt16(value) != 0x101F) continue;
                        int count = Marshal.ReadInt32(value, 8);
                        IntPtr strings = Marshal.ReadIntPtr(value, 16);
                        for (int i = 0; i < count; ++i) result.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(strings, i * IntPtr.Size)));
                    }
                    finally { PropVariantClear(value); Marshal.FreeCoTaskMem(value); Marshal.Release(item); }
                }
            }
            finally { if (list != IntPtr.Zero) Marshal.FreeCoTaskMem(list); }
            return result;
        }

        private static void Check(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFTEnumEx(Guid category, uint flags, IntPtr input, IntPtr output, out IntPtr activates, out int count);
        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int PropVariantClear(IntPtr value);

        [ComImport, Guid("FA993888-4383-415A-A930-DD472A8CF6F7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFGetService
        {
            [PreserveSig] int GetService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        }

        [ComImport, Guid("279A808D-AEC7-40C8-9C6B-A6B492C78A66"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaSource
        {
            void GetEvent(); void BeginGetEvent(); void EndGetEvent(); void QueueEvent(); void GetCharacteristics();
            [PreserveSig] int CreatePresentationDescriptor(out IMFPresentationDescriptor presentation);
        }

        [ComImport, Guid("03CB2711-24D7-4DB6-A17F-F3A7A479A536"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFPresentationDescriptor
        {
            void A01(); void A02(); void A03(); void A04(); void A05(); void A06(); void A07(); void A08(); void A09(); void A10();
            void A11(); void A12(); void A13(); void A14(); void A15(); void A16(); void A17(); void A18(); void A19(); void A20();
            void A21(); void A22(); void A23(); void A24(); void A25(); void A26(); void A27(); void A28(); void A29(); void A30();
            [PreserveSig] int GetStreamDescriptorCount(out int count);
            [PreserveSig] int GetStreamDescriptorByIndex(int index, out int selected, out IMFStreamDescriptor stream);
        }

        [ComImport, Guid("56C03D9C-9DBB-45F5-AB4B-D80F47C05938"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFStreamDescriptor
        {
            void A01(); void A02(); void A03(); void A04(); void A05(); void A06(); void A07(); void A08(); void A09(); void A10();
            void A11(); void A12(); void A13(); void A14(); void A15(); void A16(); void A17(); void A18(); void A19(); void A20();
            void A21(); void A22(); void A23(); void A24(); void A25(); void A26(); void A27(); void A28(); void A29(); void A30();
            [PreserveSig] int GetStreamIdentifier(out int id);
            [PreserveSig] int GetMediaTypeHandler(out IMFMediaTypeHandler handler);
        }

        [ComImport, Guid("E93DCF6C-4B07-4E1E-8123-AA16ED6EADF5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaTypeHandler
        {
            void IsMediaTypeSupported(); void GetMediaTypeCount(); void GetMediaTypeByIndex(); void SetCurrentMediaType();
            [PreserveSig] int GetCurrentMediaType([MarshalAs(UnmanagedType.IUnknown)] out object type);
        }

        [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFAttributes
        {
            [PreserveSig] int GetItem(ref Guid key, IntPtr value);
            void GetItemType(); void CompareItem(); void Compare();
            [PreserveSig] int GetUINT32(ref Guid key, out int value);
            void GetUINT64(); void GetDouble(); void GetGUID(); void GetStringLength(); void GetString();
            [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out int length);
            void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid key, int value);
            void SetUINT64(); void SetDouble(); void SetGUID();
            [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
        }
    }
}
