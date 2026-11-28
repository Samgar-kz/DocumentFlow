namespace DocumentFlow.Application.Documents;

/// <summary>SQL tags (<c>TagWith</c>) that identify queries in logs and let tests line up racing requests.</summary>
public static class DocumentQueryTags
{
    public const string LoadDocument = "documentflow:load-document";
}
