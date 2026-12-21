"""
Audio_HD - Audio Devices Enumerator
"""
class AudioDevices:
    @staticmethod
    def get_output_devices():
        return [{"id": "default", "name": "Dispositivo Predeterminado de Windows (Auriculares / DAC)", "is_default": True}]
