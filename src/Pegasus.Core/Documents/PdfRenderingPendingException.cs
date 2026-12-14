namespace Pegasus.Core.Documents;

/// <summary>Box is still preparing a document's PDF rendering.</summary>
public sealed class PdfRenderingPendingException : TimeoutException
{
    public PdfRenderingPendingException() : base("Box is still making the PDF representation.") { }
}
