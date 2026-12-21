using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Audio_HD.Core.Dsp
{
    /// <summary>
    /// Analizador RTA (Real-Time Analyzer) de consola digital.
    /// Captura el flujo PCM estéreo real de Windows mediante WASAPI Loopback,
    /// calcula la FFT con ventana de Hanning y descompone la señal en bandas logarítmicas
    /// de frecuencia con balística profesional (ataque rápido y caída suave).
    /// </summary>
    public class RealtimeRtaAnalyzer : IDisposable
    {
        private WasapiLoopbackCapture? _capture;
        private readonly object _lock = new();

        private const int FftSize = 1024;
        private readonly float[] _sampleBuffer = new float[FftSize];
        private int _sampleCount = 0;

        // Arrays preasignados para FFT de cero asignaciones en caliente
        private readonly float[] _fftReal = new float[FftSize];
        private readonly float[] _fftImag = new float[FftSize];
        private readonly float[] _hanningWindow = new float[FftSize];

        // 64 Bandas logarítmicas de 20 Hz a 20 kHz (RTA estándar)
        public const int BandCount = 64;
        private readonly float[] _currentBands = new float[BandCount];
        private readonly float[] _smoothBands = new float[BandCount];
        private readonly int[] _bandFftBins = new int[BandCount + 1];

        private bool _isRunning = false;
        private int _sampleRate = 48000;

        public RealtimeRtaAnalyzer()
        {
            // Precomputar ventana Hanning
            for (int i = 0; i < FftSize; i++)
            {
                _hanningWindow[i] = 0.5f * (1.0f - (float)Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));
            }

            ComputeBandBins(48000);
            Start();
        }

        private void ComputeBandBins(int sampleRate)
        {
            _sampleRate = Math.Max(22050, sampleRate);
            double minFreq = 25.0;
            double maxFreq = Math.Min(20000.0, _sampleRate / 2.0);

            for (int i = 0; i <= BandCount; i++)
            {
                double frac = (double)i / BandCount;
                double freq = minFreq * Math.Pow(maxFreq / minFreq, frac);
                int bin = (int)Math.Round((freq / _sampleRate) * FftSize);
                _bandFftBins[i] = Math.Clamp(bin, 1, FftSize / 2);
            }
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_isRunning) return;
                try
                {
                    _capture = new WasapiLoopbackCapture();
                    ComputeBandBins(_capture.WaveFormat.SampleRate);

                    _capture.DataAvailable += OnDataAvailable;
                    _capture.RecordingStopped += (s, e) =>
                    {
                        // Reiniciar suavemente si el dispositivo de renderizado cambia
                    };
                    _capture.StartRecording();
                    _isRunning = true;
                }
                catch
                {
                    _isRunning = false;
                }
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (!_isRunning) return;
                try
                {
                    _isRunning = false;
                    _capture?.StopRecording();
                    _capture?.Dispose();
                    _capture = null;
                }
                catch { }
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded == 0 || _capture == null) return;

            var format = _capture.WaveFormat;
            int channels = format.Channels;
            bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;

            if (isFloat && format.BitsPerSample == 32)
            {
                int floatCount = e.BytesRecorded / 4;
                // Mezcla a mono de los canales estéreo
                for (int i = 0; i < floatCount; i += channels)
                {
                    float sample = 0.0f;
                    for (int c = 0; c < channels; c++)
                    {
                        if (i + c < floatCount)
                        {
                            sample += BitConverter.ToSingle(e.Buffer, (i + c) * 4);
                        }
                    }
                    sample /= channels;

                    PushSample(sample);
                }
            }
            else if (format.BitsPerSample == 16)
            {
                int sampleCount = e.BytesRecorded / 2;
                for (int i = 0; i < sampleCount; i += channels)
                {
                    float sample = 0.0f;
                    for (int c = 0; c < channels; c++)
                    {
                        if (i + c < sampleCount)
                        {
                            short s16 = BitConverter.ToInt16(e.Buffer, (i + c) * 2);
                            sample += s16 / 32768.0f;
                        }
                    }
                    sample /= channels;

                    PushSample(sample);
                }
            }
        }

        private void PushSample(float s)
        {
            _sampleBuffer[_sampleCount++] = s;
            if (_sampleCount >= FftSize)
            {
                ProcessFft();
                _sampleCount = 0;
            }
        }

        private void ProcessFft()
        {
            // 1. Aplicar ventana Hanning
            for (int i = 0; i < FftSize; i++)
            {
                _fftReal[i] = _sampleBuffer[i] * _hanningWindow[i];
                _fftImag[i] = 0.0f;
            }

            // 2. Ejecutar FFT In-Place (Cooley-Tukey radix-2)
            CooleyTukeyFft(_fftReal, _fftImag, FftSize);

            // 3. Integrar magnitudes en las 64 bandas logarítmicas
            for (int b = 0; b < BandCount; b++)
            {
                int startBin = _bandFftBins[b];
                int endBin = Math.Max(startBin + 1, _bandFftBins[b + 1]);

                float sum = 0.0f;
                int count = 0;
                for (int bin = startBin; bin < endBin && bin < FftSize / 2; bin++)
                {
                    float r = _fftReal[bin];
                    float im = _fftImag[bin];
                    float mag = (float)Math.Sqrt(r * r + im * im) * 2.0f / FftSize;
                    sum += mag;
                    count++;
                }

                float avgMag = count > 0 ? (sum / count) : 0.0f;

                // Ganancia compensatoria para frecuencias altas y bajas (curva RTA ponderada)
                float freqWeight = 1.0f + (float)Math.Log10(b + 2) * 1.5f;
                float scaledMag = Math.Clamp(avgMag * freqWeight * 4.5f, 0.0f, 1.0f);

                _currentBands[b] = scaledMag;
            }
        }

        /// <summary>
        /// Obtiene un snapshot de las bandas RTA actuales con balística suave (ataque instantáneo y caída exponencial).
        /// </summary>
        public void GetRtaBands(float[] destination, float masterPeak)
        {
            int len = Math.Min(destination.Length, BandCount);
            bool hasRealSignal = _isRunning && masterPeak > 0.005f;

            for (int i = 0; i < len; i++)
            {
                float target = hasRealSignal ? _currentBands[i] : 0.0f;

                // Balística de consola profesional: sube rápido, cae con suavidad
                if (target > _smoothBands[i])
                {
                    _smoothBands[i] = _smoothBands[i] * 0.3f + target * 0.7f;
                }
                else
                {
                    _smoothBands[i] = _smoothBands[i] * 0.82f;
                }

                destination[i] = _smoothBands[i];
            }
        }

        private static void CooleyTukeyFft(float[] real, float[] imag, int n)
        {
            // Reordenamiento Bit-Reversal
            int j = 0;
            for (int i = 0; i < n - 1; i++)
            {
                if (i < j)
                {
                    (real[i], real[j]) = (real[j], real[i]);
                    (imag[i], imag[j]) = (imag[j], imag[i]);
                }
                int k = n >> 1;
                while (k <= j)
                {
                    j -= k;
                    k >>= 1;
                }
                j += k;
            }

            // Mariposas FFT
            for (int l = 2; l <= n; l <<= 1)
            {
                float angle = (float)(-2.0 * Math.PI / l);
                float wStepR = (float)Math.Cos(angle);
                float wStepI = (float)Math.Sin(angle);

                int halfL = l >> 1;
                for (int i = 0; i < n; i += l)
                {
                    float wR = 1.0f;
                    float wI = 0.0f;
                    for (int m = 0; m < halfL; m++)
                    {
                        int posA = i + m;
                        int posB = posA + halfL;

                        float tR = wR * real[posB] - wI * imag[posB];
                        float tI = wR * imag[posB] + wI * real[posB];

                        real[posB] = real[posA] - tR;
                        imag[posB] = imag[posA] - tI;
                        real[posA] += tR;
                        imag[posA] += tI;

                        float nextWR = wR * wStepR - wI * wStepI;
                        wI = wR * wStepI + wI * wStepR;
                        wR = nextWR;
                    }
                }
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
