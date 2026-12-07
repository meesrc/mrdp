using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Mrdp.Session
{
    // IMsRdpExtendedSettings — a name/value property bag on the RDP control for "extended" settings, notably
    // DesktopScaleFactor (the scale %) and DeviceScaleFactor (∈ {100,140,180}); these make the remote desktop
    // render at the client's DPI instead of tiny at 100%. It lives on its own interface (NOT the default
    // IMsRdpClient dispatch) and must be invoked by DISPID — this control's IDispatch::GetIDsOfNames does NOT
    // resolve "Property" by name (returns DISP_E_UNKNOWNNAME), so a by-name late-bound call silently fails.
    // Declaring the member with [DispId(1)] invokes it directly by id, which works (verified).
    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface IMsRdpExtendedSettings
    {
        [DispId(1)]
        void set_Property([In, MarshalAs(UnmanagedType.BStr)] string bstrPropertyName, [In] ref object pvarProperty);
    }

    // Hosts the Microsoft RDP ActiveX control (mstscax.dll, ProgID "MsTscAx.MsTscAx"). We host it without
    // generated AxInterop/Interop assemblies: AxHost wraps any ActiveX given its CLSID, and we reach the
    // control's members through late binding (`dynamic`) on the object returned by GetOcx(). The engine IS
    // the Windows RDP control; mrdp just hosts and configures it.
    public sealed class RdpAxHost : AxHost
    {
        // CLSID of MsTscAx.MsTscAx (resolved on this machine: the non-scripting RDP client control that
        // allows ClearTextPassword injection — exactly what we need for saved-credential connect).
        public const string Clsid = "8b918b82-7985-4c24-89df-c33ad2bbfbcd";

        public RdpAxHost() : base(Clsid) { }

        // The underlying COM control. Valid only after the host's window handle exists.
        public object GetControl() => GetOcx();
    }
}
