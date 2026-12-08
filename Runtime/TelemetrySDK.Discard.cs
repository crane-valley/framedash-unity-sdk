#nullable enable

using System;
using System.Threading;
using UnityEngine;

namespace Framedash
{
	public sealed partial class TelemetrySDK
	{
		// The Awake capture is missing before any component exists, and while a game's Awake that
		// initializes the SDK runs before the SDK component's own Awake.
		private static int s_mainThreadId = -1;
		private volatile bool _discarding;
		private bool _discarded;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
		private static void CaptureMainThreadId()
		{
			s_mainThreadId = Thread.CurrentThread.ManagedThreadId;
		}

		public bool ShutdownAndDiscard()
		{
			if (Thread.CurrentThread.ManagedThreadId != s_mainThreadId)
			{
				SdkLog.Warning("[Framedash] ShutdownAndDiscard() must be called from the main thread. Ignored.");
				return false;
			}
			if (_discarding || !_initialized) return false;

			bool began = false;
			int dropped = 0;
			bool deleted = false;
			Exception? failure = null;
			try
			{
				FilePersistence queueFile;
				using (SdkLog.Hold())
				lock (_lifecycleGate)
				{
					if (_discarding || !_initialized) return false;
					_discarding = true;
					began = true;
					_initialized = false;
					_discarded = true;
					// Before any coroutine is stopped: a stopped flush's finally persists its batch
					// while its generation is still current.
					_flushGeneration++;
					_transport.StopSending();
					if (_flushCoroutine != null) StopCoroutine(_flushCoroutine);
					if (_inFlightFlush != null) StopCoroutine(_inFlightFlush);
					_inFlightFlush = null;
					_performanceRun = null;
					dropped = _buffer.DequeueAll().Length + (_inFlightBatch?.Length ?? 0)
						+ (_retainedBlockingBatch?.Length ?? 0);
					_inFlightBatch = null;
					_retainedBlockingBatch = null;
					_inFlightPersistedCount = 0;
					_pendingPersistedEventsToAck = 0;
					queueFile = _queueFile ?? new FilePersistence(
						FilePersistence.DefaultQueueFilePath(_transport.EndpointUrl + "\n" + _effectiveApiKey));
					_queueFile = null;
				}
				// Outside the lifecycle lock for the same reason as Shutdown's drain.
				dropped += _offlineQueue.Discard();
				deleted = queueFile.DeleteUnderClaim();
			}
			catch (Exception e)
			{
				failure = e;
				deleted = false;
			}
			finally
			{
				if (began) _discarding = false;
			}

			if (failure != null) SdkLog.Error($"[Framedash] ShutdownAndDiscard() failed: {failure}");
			if (!began) return false;
			SdkLog.Info($"[Framedash] SDK shut down; {dropped} unsent event(s) discarded.");
			return ReportQueueDeleted(deleted);
		}

		public static bool DeleteOfflineQueue(string apiKey, string? endpointUrl)
		{
			try
			{
				if (Thread.CurrentThread.ManagedThreadId != s_mainThreadId)
				{
					SdkLog.Warning("[Framedash] DeleteOfflineQueue() must be called from the main thread. Ignored.");
					return false;
				}
				TelemetrySDK? sdk = s_instance;
				if ((sdk != null && (sdk._initialized || sdk._discarding)) || string.IsNullOrEmpty(apiKey)) return false;
				string endpoint = string.IsNullOrEmpty(endpointUrl) ? DefaultEndpointUrl : endpointUrl;
				return ReportQueueDeleted(
					new FilePersistence(FilePersistence.DefaultQueueFilePath(endpoint + "\n" + apiKey)).DeleteUnderClaim());
			}
			catch (Exception e)
			{
				SdkLog.Error($"[Framedash] DeleteOfflineQueue() failed: {e}");
				return false;
			}
		}

		private static bool ReportQueueDeleted(bool deleted)
		{
			if (!deleted)
			{
				SdkLog.Warning("[Framedash] The offline queue could not be confirmed deleted; call TelemetrySDK.DeleteOfflineQueue() to retry.");
				return false;
			}
#if UNITY_WEBGL
			// The browser copy in IndexedDB is synced from this file system at times the SDK does not control.
			SdkLog.Warning("[Framedash] On WebGL the browser's stored copy of the offline queue cannot be confirmed deleted.");
			return false;
#else
			return true;
#endif
		}
	}
}
