using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics.Effects;
using Windows.UI.Composition;
using WinRT;

namespace GlassBar.Rendering;

/// <summary>
/// Zero-dependency COM/WinRT bridge exposing Direct2D built-in effects (GaussianBlur, Saturation)
/// to Windows.UI.Composition.Compositor.CreateEffectFactory via IGraphicsEffectD2D1Interop.
/// </summary>
public static unsafe class D2D1EffectBridge
{
    private static readonly Guid CLSID_D2D1GaussianBlur = new("1feb6d69-2fe6-4ac9-8c58-1d7f93e7a6a5");
    private static readonly Guid CLSID_D2D1Saturation = new("5cb2d9cf-327d-459f-a0ce-40c0b2086bf7");

    private static readonly Guid IID_IInspectable = new("AF86E2E0-B12D-4c6a-9C5A-D7AA65101E90");
    private static readonly Guid IID_IGraphicsEffect = new("CB51C0CE-8FE6-4636-B202-861FAA07D8F3");
    private static readonly Guid IID_IGraphicsEffectSource = new("2D8F9DDC-4339-4EB9-9216-F9DEB75658A2");
    private static readonly Guid IID_IGraphicsEffectD2D1Interop = new("2FC57384-A068-44D7-A331-30982FCF7177");

    private static readonly EffectComWrappers Wrappers = new();

    public static CompositionEffectBrush CreateLiquidGlassBackdropBrush(
        Compositor compositor,
        float blurRadius,
        float saturation)
    {
        var sourceParam = new CompositionEffectSourceParameter("source");
        nint sourceAbi = MarshalInterface<IGraphicsEffectSource>.FromManaged(sourceParam);

        var blurNode = new D2D1EffectNode(
            name: "Blur",
            effectId: CLSID_D2D1GaussianBlur,
            properties:
            [
                PropertyValue.CreateSingle(Math.Clamp(blurRadius, 0f, 100f)), // D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION
                PropertyValue.CreateUInt32(1u),                               // D2D1_GAUSSIANBLUR_OPTIMIZATION_BALANCED
                PropertyValue.CreateUInt32(1u)                                // D2D1_BORDER_MODE_HARD
            ],
            namedMappings: new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
            {
                ["BlurAmount"] = 0u
            },
            sources: [sourceAbi]);

        nint blurAbi = Wrappers.GetOrCreateComInterfaceForObject(blurNode, CreateComInterfaceFlags.None);

        var satNode = new D2D1EffectNode(
            name: "Saturation",
            effectId: CLSID_D2D1Saturation,
            properties:
            [
                PropertyValue.CreateSingle(Math.Clamp(saturation, 0f, 2f))    // D2D1_SATURATION_PROP_SATURATION
            ],
            namedMappings: new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
            {
                ["Saturation"] = 0u
            },
            sources: [blurAbi]);

        nint satAbi = Wrappers.GetOrCreateComInterfaceForObject(satNode, CreateComInterfaceFlags.None);
        try
        {
            IGraphicsEffect rootEffect = MarshalInterface<IGraphicsEffect>.FromAbi(satAbi);
            CompositionEffectFactory factory = compositor.CreateEffectFactory(
                rootEffect,
                ["Blur.BlurAmount", "Saturation.Saturation"]);
            CompositionEffectBrush brush = factory.CreateBrush();
            CompositionBackdropBrush hostBackdrop = compositor.CreateHostBackdropBrush();
            brush.SetSourceParameter("source", hostBackdrop);
            return brush;
        }
        finally
        {
            Marshal.Release(satAbi);
            Marshal.Release(blurAbi);
            Marshal.Release(sourceAbi);
        }
    }

    private sealed class D2D1EffectNode
    {
        public string Name { get; set; }
        public Guid EffectId { get; }
        public object[] Properties { get; }
        public Dictionary<string, uint> NamedMappings { get; }
        public nint[] Sources { get; }

        public D2D1EffectNode(
            string name,
            Guid effectId,
            object[] properties,
            Dictionary<string, uint> namedMappings,
            nint[] sources)
        {
            Name = name;
            EffectId = effectId;
            Properties = properties;
            NamedMappings = namedMappings;
            Sources = sources;
            foreach (nint src in sources)
                if (src != 0) Marshal.AddRef(src);
        }

        ~D2D1EffectNode()
        {
            foreach (nint src in Sources)
                if (src != 0) Marshal.Release(src);
        }
    }

    private sealed class EffectComWrappers : ComWrappers
    {
        private static readonly nint InspectableVtable;
        private static readonly nint GraphicsEffectVtable;
        private static readonly nint GraphicsEffectSourceVtable;
        private static readonly nint D2D1InteropVtable;

        static EffectComWrappers()
        {
            GetIUnknownImpl(out nint fpQueryInterface, out nint fpAddRef, out nint fpRelease);

            // IInspectable (6 slots)
            nint* insp = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(EffectComWrappers), sizeof(nint) * 6);
            insp[0] = fpQueryInterface;
            insp[1] = fpAddRef;
            insp[2] = fpRelease;
            insp[3] = (nint)(delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)&GetIids;
            insp[4] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&GetRuntimeClassName;
            insp[5] = (nint)(delegate* unmanaged[Stdcall]<nint, int*, int>)&GetTrustLevel;
            InspectableVtable = (nint)insp;

            // IGraphicsEffectSource (same 6 slots as IInspectable)
            GraphicsEffectSourceVtable = InspectableVtable;

            // IGraphicsEffect (8 slots: IInspectable + get_Name + put_Name)
            nint* ge = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(EffectComWrappers), sizeof(nint) * 8);
            ge[0] = fpQueryInterface;
            ge[1] = fpAddRef;
            ge[2] = fpRelease;
            ge[3] = insp[3];
            ge[4] = insp[4];
            ge[5] = insp[5];
            ge[6] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&GetName;
            ge[7] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, int>)&PutName;
            GraphicsEffectVtable = (nint)ge;

            // IGraphicsEffectD2D1Interop (9 slots: IUnknown + 6 methods)
            nint* d2d = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(EffectComWrappers), sizeof(nint) * 9);
            d2d[0] = fpQueryInterface;
            d2d[1] = fpAddRef;
            d2d[2] = fpRelease;
            d2d[3] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, int>)&GetEffectId;
            d2d[4] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, uint*, int*, int>)&GetNamedPropertyMapping;
            d2d[5] = (nint)(delegate* unmanaged[Stdcall]<nint, uint*, int>)&GetPropertyCount;
            d2d[6] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)&GetProperty;
            d2d[7] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)&GetSource;
            d2d[8] = (nint)(delegate* unmanaged[Stdcall]<nint, uint*, int>)&GetSourceCount;
            D2D1InteropVtable = (nint)d2d;
        }

        private static readonly ComInterfaceEntry* Entries = CreateEntries();

        private static ComInterfaceEntry* CreateEntries()
        {
            var e = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(
                typeof(EffectComWrappers), sizeof(ComInterfaceEntry) * 4);
            e[0] = new ComInterfaceEntry { IID = IID_IGraphicsEffect, Vtable = GraphicsEffectVtable };
            e[1] = new ComInterfaceEntry { IID = IID_IGraphicsEffectSource, Vtable = GraphicsEffectSourceVtable };
            e[2] = new ComInterfaceEntry { IID = IID_IGraphicsEffectD2D1Interop, Vtable = D2D1InteropVtable };
            e[3] = new ComInterfaceEntry { IID = IID_IInspectable, Vtable = InspectableVtable };
            return e;
        }

        protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
        {
            count = 4;
            return Entries;
        }

        protected override object CreateObject(nint externalComObject, CreateObjectFlags flags)
            => throw new NotSupportedException();

        protected override void ReleaseObjects(System.Collections.IEnumerable objects) { }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetIids(nint thisPtr, uint* iidCount, nint* iids)
        {
            *iidCount = 0;
            *iids = 0;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetRuntimeClassName(nint thisPtr, nint* className)
        {
            *className = MarshalString.FromManaged("GlassBar.Rendering.D2D1EffectNode");
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetTrustLevel(nint thisPtr, int* trustLevel)
        {
            *trustLevel = 0; // BaseTrust
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetName(nint thisPtr, nint* name)
        {
            var node = ComInterfaceDispatch.GetInstance<D2D1EffectNode>((ComInterfaceDispatch*)thisPtr);
            *name = MarshalString.FromManaged(node.Name);
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int PutName(nint thisPtr, nint name)
        {
            var node = ComInterfaceDispatch.GetInstance<D2D1EffectNode>((ComInterfaceDispatch*)thisPtr);
            node.Name = MarshalString.FromAbi(name);
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetEffectId(nint thisPtr, Guid* id)
        {
            var node = ComInterfaceDispatch.GetInstance<D2D1EffectNode>((ComInterfaceDispatch*)thisPtr);
            *id = node.EffectId;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetNamedPropertyMapping(nint thisPtr, nint namePtr, uint* index, int* mapping)
        {
            var node = ComInterfaceDispatch.GetInstance<D2D1EffectNode>((ComInterfaceDispatch*)thisPtr);
            string? propName = Marshal.PtrToStringUni(namePtr);
            if (propName is not null && node.NamedMappings.TryGetValue(propName, out uint idx))
            {
                *index = idx;
                *mapping = 1; // GRAPHICS_EFFECT_PROPERTY_MAPPING_DIRECT
                return 0;
            }
            *index = 0;
            *mapping = 0;
            return unchecked((int)0x80070057); // E_INVALIDARG
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetPropertyCount(nint thisPtr, uint* count)
        {
            var node = ComInterfaceDispatch.GetInstance<D2D1EffectNode>((ComInterfaceDispatch*)thisPtr);
            *count = (uint)node.Properties.Length;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetProperty(nint thisPtr, uint index, nint* value)
        {
            var node = ComInterfaceDispatch.GetInstance<D2D1EffectNode>((ComInterfaceDispatch*)thisPtr);
            if (index >= node.Properties.Length)
            {
                *value = 0;
                return unchecked((int)0x80070057);
            }
            nint insp = MarshalInspectable<object>.FromManaged(node.Properties[index]);
            try
            {
                Guid iidPropVal = new("4BD682DD-7554-40E9-9A9B-82654EDE7E62");
                int hr = Marshal.QueryInterface(insp, in iidPropVal, out nint pv);
                *value = pv;
                return hr;
            }
            finally
            {
                Marshal.Release(insp);
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetSource(nint thisPtr, uint index, nint* source)
        {
            var node = ComInterfaceDispatch.GetInstance<D2D1EffectNode>((ComInterfaceDispatch*)thisPtr);
            if (index >= node.Sources.Length)
            {
                *source = 0;
                return unchecked((int)0x80070057);
            }
            nint src = node.Sources[index];
            if (src != 0) Marshal.AddRef(src);
            *source = src;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetSourceCount(nint thisPtr, uint* count)
        {
            var node = ComInterfaceDispatch.GetInstance<D2D1EffectNode>((ComInterfaceDispatch*)thisPtr);
            *count = (uint)node.Sources.Length;
            return 0;
        }
    }
}
