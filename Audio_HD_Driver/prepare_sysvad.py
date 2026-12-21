"""Genera el prototipo de SONDA a partir de la revisión validada de SysVAD."""

from pathlib import Path
import re
from shutil import copy2
import sys
from zipfile import ZipFile


COMMIT = "d49bb7d72f3651952b2b6e4ad28d14fe2247eb69"
SDK = "10.0.28000.0"
HERE = Path(__file__).resolve().parent


def change(source, old, new):
    if source.count(old) != 1:
        raise ValueError(f"No se encontró un único punto de integración para {old[:80]!r}")
    return source.replace(old, new, 1)


def trim_formats(source, table):
    pattern = rf"({table}\[\]\s*=\s*\{{\n)(.*?)(\n\}};)"
    match = re.search(pattern, source, re.S)
    if match is None:
        raise ValueError(f"Falta tabla de formatos {table}")
    entries = re.findall(r"^    \{[^\n]*\n.*?^    \},?(?=\n|$)", match[2], re.M | re.S)
    wanted = [entry for entry in entries if re.search(r"WAVE_FORMAT_EXTENSIBLE,\s*[12],\s*48000,", entry)]
    if len(wanted) != 1:
        raise ValueError(f"No se encontró un único formato PCM a 48 kHz en {table}")
    source = source[:match.start(2)] + wanted[0].rstrip(",") + source[match.end(2):]
    return re.sub(rf"&{table}\[\d+\](\.DataFormat)?([^\n]*?)\s*//[^\n]*",
                  rf"&{table}[0]\1\2", source)


def prepare(archive_path, destination):
    if destination.exists():
        raise FileExistsError(f"Usa una carpeta nueva para generar el prototipo: {destination}")
    with ZipFile(archive_path) as archive:
        if archive.comment.decode() != COMMIT:
            raise ValueError(f"Se necesita la revisión de SysVAD {COMMIT}")
        for member in archive.namelist():
            relative = member.partition("/")[2]
            if member.endswith("/") or not (relative == "LICENSE" or relative.startswith("audio/sysvad/")):
                continue
            output = destination / relative
            if not output.resolve().is_relative_to(destination.resolve()):
                raise ValueError(f"Ruta del archivo fuera del destino: {relative}")
            output.parent.mkdir(parents=True, exist_ok=True)
            output.write_bytes(archive.read(member))

    root = destination / "audio" / "sysvad"

    def update(name, edit):
        path = root / name
        path.write_text(edit(path.read_text(encoding="utf-8-sig")), encoding="utf-8")

    (root / "SondaPcmFifo.h").write_bytes((HERE / "SondaPcmFifo.h").read_bytes())
    update("TabletAudioSample/minipairs.h", lambda source: change(change(source,
        "    &SpeakerHpMiniports,\n    &HdmiMiniports,\n    &SpdifMiniports,\n", ""),
        "    &MicArray1Miniports,\n    &MicArray2Miniports,\n    &MicArray3Miniports,\n", ""))
    update("TabletAudioSample/micinwavtable.h", lambda source: trim_formats(source, "MicInPinSupportedDeviceFormats")
        .replace("MICIN_MIN_SAMPLE_RATE               8000", "MICIN_MIN_SAMPLE_RATE               48000"))
    update("EndpointsCommon/speakerwavtable.h", lambda source: trim_formats(source, "SpeakerHostPinSupportedDeviceFormats")
        .replace("SPEAKER_HOST_MIN_SAMPLE_RATE                24000", "SPEAKER_HOST_MIN_SAMPLE_RATE                48000")
        .replace("SPEAKER_HOST_MAX_SAMPLE_RATE                96000", "SPEAKER_HOST_MAX_SAMPLE_RATE                48000"))

    update("common.h", lambda source: change(source,
        "DECLARE_INTERFACE_(IAdapterCommon, IUnknown)\n{",
        """DECLARE_INTERFACE_(IAdapterCommon, IUnknown)
{
    STDMETHOD_(VOID, WriteSondaCable)(_In_reads_(frames * 2) const SHORT* samples, ULONG frames) PURE;
    STDMETHOD_(VOID, ReadSondaCable)(_Out_writes_(frames) SHORT* samples, ULONG frames) PURE;
    STDMETHOD_(VOID, ClearSondaCable)() PURE;
"""))
    update("common.cpp", lambda source: change(change(change(source,
        "class CAdapterCommon :", '#include "SondaPcmFifo.h"\n\nclass CAdapterCommon :'),
        "        DWORD                   m_dwIdleRequests;", """        DWORD                   m_dwIdleRequests;
        KSPIN_LOCK              m_SondaLock;
        SondaPcmFifo             m_SondaCable;
"""),
        "        ~CAdapterCommon();", """        ~CAdapterCommon();

        STDMETHODIMP_(VOID) WriteSondaCable(const SHORT* samples, ULONG frames);
        STDMETHODIMP_(VOID) ReadSondaCable(SHORT* samples, ULONG frames);
        STDMETHODIMP_(VOID) ClearSondaCable();
""").replace("    InitializeListHead(&m_SubdeviceCache);",
        "    InitializeListHead(&m_SubdeviceCache);\n    KeInitializeSpinLock(&m_SondaLock);", 1) + """

#pragma code_seg()
STDMETHODIMP_(VOID) CAdapterCommon::WriteSondaCable(const SHORT* samples, ULONG frames)
{
    KIRQL previous;
    KeAcquireSpinLock(&m_SondaLock, &previous);
    m_SondaCable.WriteStereo(samples, frames);
    KeReleaseSpinLock(&m_SondaLock, previous);
}

STDMETHODIMP_(VOID) CAdapterCommon::ReadSondaCable(SHORT* samples, ULONG frames)
{
    KIRQL previous;
    KeAcquireSpinLock(&m_SondaLock, &previous);
    m_SondaCable.ReadMono(samples, frames);
    KeReleaseSpinLock(&m_SondaLock, previous);
}

STDMETHODIMP_(VOID) CAdapterCommon::ClearSondaCable()
{
    KIRQL previous;
    KeAcquireSpinLock(&m_SondaLock, &previous);
    m_SondaCable.Clear();
    KeReleaseSpinLock(&m_SondaLock, previous);
}
""")

    def stream(source):
        source = change(source, """        if (!g_DoNotCreateDataFiles)
        {
            // Read from buffer and write to a file.
            ReadBytes(ByteDisplacement);
        }""", """        if (m_pMiniport->m_DeviceType == eSpeakerDevice)
        {
            ReadBytes(ByteDisplacement);
        }""")
        source = change(source, "case KSSTATE_STOP:\n", """case KSSTATE_STOP:
            if (!m_bCapture && m_pMiniport->m_DeviceType == eSpeakerDevice)
                pAdapterComm->ClearSondaCable();
""")
        source = change(source, "case KSSTATE_PAUSE:\n", """case KSSTATE_PAUSE:
            if (!m_bCapture && m_pMiniport->m_DeviceType == eSpeakerDevice)
                pAdapterComm->ClearSondaCable();
""")
        source = change(source,
            "            m_ToneGenerator.GenerateSine(m_pDmaBuffer + bufferOffset, runWrite);",
            """        if (m_pMiniport->m_DeviceType == eMicInDevice &&
            m_pWfExt->Format.nSamplesPerSec == 48000 &&
            m_pWfExt->Format.nChannels == 1 &&
            m_pWfExt->Format.wBitsPerSample == 16 &&
            (bufferOffset | runWrite) % sizeof(SHORT) == 0)
        {
            m_pMiniport->GetAdapterCommObj()->ReadSondaCable(
                reinterpret_cast<SHORT*>(m_pDmaBuffer + bufferOffset), runWrite / sizeof(SHORT));
        }
        else
            RtlZeroMemory(m_pDmaBuffer + bufferOffset, runWrite);""")
        source = change(source, "        m_SaveData.WriteData(m_pDmaBuffer + bufferOffset, runWrite);",
            """        const auto& format = m_pWfExt->Format;
        if (format.nSamplesPerSec == 48000 && format.nChannels == 2 &&
            format.wBitsPerSample == 16 && (bufferOffset | runWrite) % (2 * sizeof(SHORT)) == 0 &&
            (format.wFormatTag == WAVE_FORMAT_PCM ||
             (format.wFormatTag == WAVE_FORMAT_EXTENSIBLE && format.cbSize >= 22 &&
              IsEqualGUID(m_pWfExt->SubFormat, KSDATAFORMAT_SUBTYPE_PCM))))
        {
            m_pMiniport->GetAdapterCommObj()->WriteSondaCable(
                reinterpret_cast<const SHORT*>(m_pDmaBuffer + bufferOffset), runWrite / (2 * sizeof(SHORT)));
        }""")
        mark = "    ULONG bufferOffset = m_ullLinearPosition % m_ulDmaBufferSize;"
        if source.count(mark) != 2:
            raise ValueError("Se esperaban exactamente dos rutinas de copia WaveRT")
        return source.replace(mark, """    if (!m_pDmaBuffer || m_ulDmaBufferSize == 0) return;
    const ULONG length = min(ByteDisplacement, m_ulDmaBufferSize);
    ULONG bufferOffset = (m_ullLinearPosition + ByteDisplacement - length) % m_ulDmaBufferSize;
    ByteDisplacement = length;""")

    update("EndpointsCommon/minwavertstream.cpp", stream)

    def remove_sideband(source):
        source, count = re.subn(
            r"^    if \(IsSidebandDevice\(\) && m_pSidebandDevice->Is(?:Volume|Mute)Supported\(m_DeviceType\)\)\n"
            r"    \{\n.*?^    \}\n    else\n",
            "", source, flags=re.M | re.S)
        if count != 8:
            raise ValueError("Cambió la lógica sideband de SysVAD")
        return source

    update("EndpointsCommon/MiniportAudioEngineNode.cpp", remove_sideband)

    def driver_project(source):
        source = source.replace(";SYSVAD_BTH_BYPASS", "").replace(";SYSVAD_USB_SIDEBAND", "")
        source = source.replace("<TargetName>TabletAudioSample</TargetName>", "<TargetName>SondaCable</TargetName>")
        source = source.replace("<PlatformToolset>WindowsKernelModeDriver10.0</PlatformToolset>",
                                "<PlatformToolset>v145</PlatformToolset>")
        source = change(source, r'<Import Project="$(VCTargetsPath)\Microsoft.Cpp.props" />',
            r'''<Import Project="$(VCTargetsPath)\Microsoft.Cpp.props" />
  <PropertyGroup>
    <IsKernelModeToolset>true</IsKernelModeToolset>
    <DDKPlatform>x64</DDKPlatform>
    <DDK_INC_PATH>$(WDKContentRoot)Include\$(WDKBuildFolder)\km\</DDK_INC_PATH>
    <DDK_LIB_PATH>$(WDKContentRoot)Lib\$(WDKBuildFolder)\km\x64\</DDK_LIB_PATH>
    <KMDF_LIB_PATH>$(WDKContentRoot)Lib\wdf\kmdf\x64\</KMDF_LIB_PATH>
    <KMDF_INC_PATH>$(WDKContentRoot)Include\wdf\kmdf\</KMDF_INC_PATH>
  </PropertyGroup>
  <Import Project="$(WDKContentRoot)build\$(WDKBuildFolder)\WindowsDriver.Default.props" />
  <Import Project="$(WDKContentRoot)build\$(WDKBuildFolder)\x64\ImportAfter\WDK.x64.WindowsKernelModeDriver.Platform.props" />
  <PropertyGroup>
    <IncludePath>$(DDK_INC_PATH);$(DDK_INC_PATH)crt;$(WDKContentRoot)Include\$(WDKBuildFolder)\ucrt;$(VC_IncludePath);$(IncludePath)</IncludePath>
  </PropertyGroup>''')
        return change(source, r'<Import Project="$(VCTargetsPath)\Microsoft.Cpp.targets" />',
            r'''<Import Project="$(VCTargetsPath)\Microsoft.Cpp.targets" />
  <Import Project="$(WDKContentRoot)build\$(WDKBuildFolder)\WindowsDriver.Common.targets" />''')

    for project in ("TabletAudioSample/TabletAudioSample.vcxproj", "EndpointsCommon/EndpointsCommon.vcxproj"):
        update(project, driver_project)
    for item in ("ComponentizedAudioSample.inx", "ComponentizedAudioSampleExtension.inx", "ComponentizedApoSample.inx"):
        (root / "TabletAudioSample" / item).unlink()
    inf = root / "TabletAudioSample" / "SondaCable.inx"
    inf.write_bytes((HERE / "SondaCable.inx").read_bytes())


def prepare_toolchain(cache):
    kit = cache / "toolchain"
    for name in ("microsoft.windows.sdk.cpp.nupkg", "microsoft.windows.sdk.cpp.x64.nupkg", "wdk-x64.nupkg"):
        with ZipFile(cache / name) as archive:
            for member in archive.namelist():
                if member.endswith("/") or not member.startswith("c/"):
                    continue
                output = kit / member.removeprefix("c/")
                if not output.resolve().is_relative_to(kit.resolve()):
                    raise ValueError(f"Ruta del paquete fuera del destino: {member}")
                output.parent.mkdir(parents=True, exist_ok=True)
                output.write_bytes(archive.read(member))

    for kind in ("um", "ucrt"):
        libraries = kit / "Lib" / SDK / kind / "x64"
        libraries.mkdir(parents=True, exist_ok=True)
        for library in (kit / kind / "x64").glob("*.lib"):
            copy2(library, libraries)


if __name__ == "__main__":
    if sys.argv[1] == "--toolchain":
        prepare_toolchain(Path(sys.argv[2]))
    else:
        prepare(Path(sys.argv[1]), Path(sys.argv[2]))
