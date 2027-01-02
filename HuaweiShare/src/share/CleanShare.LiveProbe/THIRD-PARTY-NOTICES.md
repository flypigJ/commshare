# CleanShare.LiveProbe

This Windows integration application links the project's CleanShare protocol
library and compiles selected Nearby radio and DTCP sources from IndependentShare.
The clean-room scope of the protocol library does not extend to these adapters.
The IndependentShare DFile adapter and vendor transfer workers are not linked.

The application uses Microsoft .NET 10, Microsoft.Windows.SDK.NET.dll and
WinRT.Runtime.dll from Microsoft.Windows.SDK.NET.Ref 10.0.19041.57 and Windows
system APIs. Microsoft components retain their respective license terms.
The Intel advertising backend uses the installed Windows Bluetooth stack.
No Huawei or Honor private binary or SDK is bundled.
The desktop uses visual assets from the locally supplied HuaweiShare.hap
(phone-207-next). All Huawei marks and
artwork belong to their respective owners. This independent local preview is
not an official Huawei application. No rights to redistribute the firmware
artwork are conferred. The tray UI and launcher adapt this workspace's
CommShare implementation. See dotnet-LICENSE.txt and dotnet-ThirdPartyNotices.txt
for Microsoft .NET apphost notices. The .NET 10 Desktop Runtime for Windows x64
is installed separately.
