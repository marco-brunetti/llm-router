namespace LR.Core.Models;

/// <summary>The request queue is at capacity; callers should return 429 with Retry-After.</summary>
public sealed class QueueFullException()
    : Exception("The request queue is full.");

/// <summary>The request waited for capacity longer than the configured queue deadline.</summary>
public sealed class QueueTimeoutException()
    : TimeoutException("Request timed out while waiting in the queue.");
