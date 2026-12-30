namespace MailReminder.Infrastructure.Ollama;

/// <summary>Ollama is unreachable, timed out or returned an HTTP error. Messages stay pending and are retried later.</summary>
public sealed class OllamaUnavailableException(string message, Exception? inner = null) : ExtractorUnavailableException(message, inner);

/// <summary>The model's reply was not valid JSON for the schema. Retried once, then the message is marked Error.</summary>
public class ExtractionParseException(string message, Exception? inner = null) : ExtractionFailedException(message, inner);

/// <summary>The reply contained thinking content although thinking is off.</summary>
public sealed class ThinkingContentException() : ExtractionParseException("The model returned thinking content although think=false.");
