using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OlderLoggingTargetApp;

public class LoggingConsumer
{
    private readonly ILogger<LoggingConsumer> _logger = NullLogger<LoggingConsumer>.Instance;

    public EventId Log()
    {
        _logger.LogDebug("hello");
        return new EventId(1);
    }
}
