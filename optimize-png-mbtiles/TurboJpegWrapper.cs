using System;
using System.Runtime.InteropServices;

namespace optimizepngmbtiles {

	public static class TurboJpegWrapper {

		private const int TJPF_BGRA = 8;
		private const int TJSAMP_420 = 2;
		private const int BytesPerPixel = 4;
		private const int Flags = 0;

		public static byte[]? Process(byte[] jpegBytes, int quality) {

			IntPtr decompressHandle = IntPtr.Zero;
			IntPtr compressHandle = IntPtr.Zero;
			IntPtr compressedBuffer = IntPtr.Zero;

			try {
				int jpegQuality = Math.Clamp(quality, 1, 100);

				decompressHandle = TurboJpegNative.tjInitDecompress();
				EnsureHandle(decompressHandle, "can't create TurboJPEG decompressor");

				EnsureSuccess(
					TurboJpegNative.tjDecompressHeader3(
						decompressHandle,
						jpegBytes,
						(UIntPtr)jpegBytes.Length,
						out int width,
						out int height,
						out _,
						out _
					),
					decompressHandle,
					"can't read JPEG header"
				);

				byte[] rawPixels = new byte[checked(width * height * BytesPerPixel)];
				int pitch = checked(width * BytesPerPixel);

				EnsureSuccess(
					TurboJpegNative.tjDecompress2(
						decompressHandle,
						jpegBytes,
						(UIntPtr)jpegBytes.Length,
						rawPixels,
						width,
						pitch,
						height,
						TJPF_BGRA,
						Flags
					),
					decompressHandle,
					"can't decompress JPEG"
				);

				compressHandle = TurboJpegNative.tjInitCompress();
				EnsureHandle(compressHandle, "can't create TurboJPEG compressor");

				UIntPtr compressedSize = UIntPtr.Zero;
				EnsureSuccess(
					TurboJpegNative.tjCompress2(
						compressHandle,
						rawPixels,
						width,
						pitch,
						height,
						TJPF_BGRA,
						ref compressedBuffer,
						ref compressedSize,
						TJSAMP_420,
						jpegQuality,
						Flags
					),
					compressHandle,
					"can't compress JPEG"
				);

				int outputLength = checked((int)compressedSize.ToUInt64());
				byte[] compressed = new byte[outputLength];
				Marshal.Copy(compressedBuffer, compressed, 0, outputLength);
				return compressed;
			} catch (Exception ex) {
				Console.WriteLine($"unexpected error: {ex}");
				return null;
			} finally {
				if (compressedBuffer != IntPtr.Zero) {
					TurboJpegNative.tjFree(compressedBuffer);
				}
				if (compressHandle != IntPtr.Zero) {
					TurboJpegNative.tjDestroy(compressHandle);
				}
				if (decompressHandle != IntPtr.Zero) {
					TurboJpegNative.tjDestroy(decompressHandle);
				}
			}
		}

		private static void EnsureHandle(IntPtr handle, string message) {
			if (handle == IntPtr.Zero) {
				throw new InvalidOperationException(message + $": {GetError(IntPtr.Zero)}");
			}
		}

		private static void EnsureSuccess(int result, IntPtr handle, string message) {
			if (result != 0) {
				throw new InvalidOperationException(message + $": {GetError(handle)}");
			}
		}

		private static string GetError(IntPtr handle) {
			IntPtr ptrError = handle == IntPtr.Zero
				? TurboJpegNative.tjGetErrorStr()
				: TurboJpegNative.tjGetErrorStr2(handle);
			return Marshal.PtrToStringAnsi(ptrError) ?? "unknown TurboJPEG error";
		}

		private static class TurboJpegNative {
			private const string DllName = "Turbojpeg.dll";

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern IntPtr tjInitCompress();

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern IntPtr tjInitDecompress();

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern int tjDecompressHeader3(
				IntPtr handle,
				[In] byte[] jpegBuf,
				UIntPtr jpegSize,
				out int width,
				out int height,
				out int jpegSubsamp,
				out int jpegColorspace
			);

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern int tjDecompress2(
				IntPtr handle,
				[In] byte[] jpegBuf,
				UIntPtr jpegSize,
				[Out] byte[] dstBuf,
				int width,
				int pitch,
				int height,
				int pixelFormat,
				int flags
			);

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern int tjCompress2(
				IntPtr handle,
				[In] byte[] srcBuf,
				int width,
				int pitch,
				int height,
				int pixelFormat,
				ref IntPtr jpegBuf,
				ref UIntPtr jpegSize,
				int jpegSubsamp,
				int jpegQual,
				int flags
			);

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern int tjDestroy(IntPtr handle);

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern void tjFree(IntPtr buffer);

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern IntPtr tjGetErrorStr();

			[DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
			public static extern IntPtr tjGetErrorStr2(IntPtr handle);
		}
	}
}
