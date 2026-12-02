using System;
using System.Collections.Generic;
using System.Threading;

namespace Suryacast.Core.Rendering
{
    /// <summary>
    /// Thread-safe single-slot presenter handoff that retains only the newest decoded frame.
    /// Stale unconsumed frames are evicted and disposed automatically when overwritten, ensuring
    /// compressed packets are never dropped pre-decode while presentation stays zero-backlog.
    /// </summary>
    public sealed class LatestFrameSlot<T> : IDisposable
    {
        private readonly object _lock = new object();
        private readonly Action<T>? _onEvicted;
        private T? _latest;
        private bool _hasPending;
        private bool _disposed;
        private long _droppedCount;
        private long _fedCount;

        public LatestFrameSlot(Action<T>? onEvicted = null)
        {
            _onEvicted = onEvicted;
        }

        public long DroppedCount => Interlocked.Read(ref _droppedCount);
        public long FedCount => Interlocked.Read(ref _fedCount);

        public bool HasPending
        {
            get
            {
                lock (_lock)
                {
                    return _hasPending;
                }
            }
        }

        /// <summary>
        /// Stages <paramref name="frame"/> as the newest frame to present.
        /// Returns <c>true</c> if the slot transitioned from empty to occupied (signaling the
        /// consumer to schedule presentation), or <c>false</c> if a prior unconsumed frame was
        /// evicted or the slot is disposed.
        /// </summary>
        public bool Feed(T frame)
        {
            T? evicted = default;
            bool hasEvicted = false;
            bool becameNonEmpty = false;
            bool rejectAsDisposed = false;

            lock (_lock)
            {
                if (_disposed)
                {
                    rejectAsDisposed = true;
                }
                else
                {
                    Interlocked.Increment(ref _fedCount);
                    if (_hasPending)
                    {
                        evicted = _latest;
                        hasEvicted = true;
                        Interlocked.Increment(ref _droppedCount);
                    }
                    else
                    {
                        _hasPending = true;
                        becameNonEmpty = true;
                    }

                    _latest = frame;
                }
            }

            if (rejectAsDisposed)
            {
                Evict(frame);
                return false;
            }

            if (hasEvicted && !EqualityComparer<T>.Default.Equals(evicted!, frame))
            {
                Evict(evicted!);
            }

            return becameNonEmpty;
        }

        public bool TryTakeLatest(out T? frame)
        {
            lock (_lock)
            {
                if (!_hasPending || _disposed)
                {
                    frame = default;
                    return false;
                }

                frame = _latest;
                _latest = default;
                _hasPending = false;
                return true;
            }
        }

        public void Clear()
        {
            T? evicted = default;
            bool hasEvicted = false;

            lock (_lock)
            {
                if (_hasPending)
                {
                    evicted = _latest;
                    _latest = default;
                    _hasPending = false;
                    hasEvicted = true;
                }
            }

            if (hasEvicted)
            {
                Evict(evicted!);
            }
        }

        public void Dispose()
        {
            T? evicted = default;
            bool hasEvicted = false;

            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;

                if (_hasPending)
                {
                    evicted = _latest;
                    _latest = default;
                    _hasPending = false;
                    hasEvicted = true;
                }
            }

            if (hasEvicted)
            {
                Evict(evicted!);
            }
        }

        private void Evict(T item)
        {
            if (_onEvicted != null)
            {
                _onEvicted(item);
            }
            else if (item is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
