using System.IO;
using DiarioDeDecisiones.Models;
using DiarioDeDecisiones.Services;

int passed = 0;
int failed = 0;

void Test(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"[OK]   {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

void AssertThrows<TException>(Action action, string message) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }
    throw new Exception(message);
}

ThreadSource SampleThread() => new()
{
    Tipo = "pull_request",
    Numero = 42,
    Repo = "org/repo",
    Title = "Adoptar UTC",
    Url = "https://github.com/org/repo/pull/42",
    State = "closed",
    Mensajes = new List<ThreadMessage>
    {
        new() { Author = "ana", Text = "Propongo guardar fechas en UTC.", Url = "https://github.com/org/repo/pull/42", Date = "2026-11-25T10:00:00Z" },
        new() { Author = "luis", Text = "Aprobado por consistencia.", Url = "https://github.com/org/repo/pull/42#issuecomment-1", Date = "2026-11-25T11:00:00Z" },
    },
};

Test("ParseAndValidateProposal accepts fenced JSON and deduplicates evidence IDs", () =>
{
    var source = SampleThread();
    var raw = """
        Aquí tienes la ficha:
        ```json
        {
          "title": "  Guardar fechas en UTC ",
          "reason": "Evita ambigüedad de zonas horarias.",
          "status": "confirmada",
          "evidence": [1, 2, 1]
        }
        ```
        """;
    var proposal = AiConsultationService.ParseAndValidateProposal(raw, source);
    Assert(proposal.Title == "Guardar fechas en UTC", "Expected trimmed title");
    Assert(proposal.Status == "confirmada", "Expected confirmada status");
    Assert(proposal.Evidence.Count == 2, "Expected 2 deduplicated URLs");
    Assert(proposal.Evidence[0] == "https://github.com/org/repo/pull/42", "First URL mismatch");
});

Test("ParseAndValidateProposal enforces acceptance criteria (no confirmada/reason without evidence)", () =>
{
    var source = SampleThread();
    var pendingNoReason = AiConsultationService.ParseAndValidateProposal(
        """{"title":"Evaluar caché","reason":"","status":"pendiente","evidence":[]}""", source);
    Assert(pendingNoReason.Status == "pendiente" && pendingNoReason.Evidence.Count == 0, "Pending without reason should pass");

    AssertThrows<InvalidDataException>(() =>
        AiConsultationService.ParseAndValidateProposal(
            """{"title":"Confirmada sin citas","reason":"","status":"confirmada","evidence":[]}""", source),
        "confirmada without evidence must fail");

    AssertThrows<InvalidDataException>(() =>
        AiConsultationService.ParseAndValidateProposal(
            """{"title":"Pendiente con motivo sin citas","reason":"Motivo inventado","status":"pendiente","evidence":[]}""", source),
        "reason without evidence must fail");

    AssertThrows<InvalidDataException>(() =>
        AiConsultationService.ParseAndValidateProposal(
            """{"title":"ID inválido","reason":"Motivo","status":"confirmada","evidence":[99]}""", source),
        "out-of-range message ID must fail");

    AssertThrows<InvalidDataException>(() =>
        AiConsultationService.ParseAndValidateProposal(
            """{"title":"URL externa","reason":"Motivo","status":"confirmada","evidence":["https://github.com/otro/repo/issues/1"]}""", source),
        "external URL must fail");
});

Test("BuildCopyPastePrompt includes instructions and numbered messages", () =>
{
    var prompt = AiConsultationService.BuildCopyPastePrompt(SampleThread());
    Assert(prompt.Contains("confirmada | pendiente"), "Missing schema");
    Assert(prompt.Contains("Propongo guardar fechas en UTC."), "Missing message body");
});

Test("JournalStore demo load and GitHub upsert are idempotent and preserve edits", () =>
{
    var cards = new List<DecisionCard>();
    Assert(JournalStore.LoadDemoCards(cards) == 3, "Expected 3 demo cards");
    cards[0].Title = "Editado";
    Assert(JournalStore.LoadDemoCards(cards) == 0, "Second demo load should not duplicate");
    Assert(cards[0].Title == "Editado", "Demo edit must be preserved");

    var thread = SampleThread();
    var card = JournalStore.UpsertGitHubThread(cards, thread);
    card.Title = "Decisión revisada";
    card.Evidence = new List<string> { "https://github.com/org/repo/pull/42" };
    card.Tags = JournalStore.ParseTags("Arquitectura, #BD, arquitectura, ci");
    Assert(card.Tags.Count == 3, "Tags should normalize and deduplicate");

    var updatedThread = SampleThread();
    updatedThread.Mensajes.Add(new ThreadMessage { Author = "eva", Text = "Confirmado", Url = "https://github.com/org/repo/pull/42#issuecomment-2" });
    var updated = JournalStore.UpsertGitHubThread(cards, updatedThread);
    Assert(updated.Id == card.Id, "Re-import must update existing card");
    Assert(updated.Title == "Decisión revisada", "Re-import must preserve edited title");
    Assert(updated.Source.Mensajes.Count == 3, "Re-import must update messages");
});

Test("JournalStore file roundtrip and ADR Markdown export", () =>
{
    var tempFile = Path.Combine(Path.GetTempPath(), "diario_test_" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        var cards = new List<DecisionCard>();
        var card = JournalStore.UpsertGitHubThread(cards, SampleThread());
        card.Title = "Guardar fechas en UTC";
        card.Reason = "Evita errores de zona horaria.";
        card.Status = "confirmada";
        card.Published = true;
        card.Tags = new List<string> { "arquitectura", "fechas" };
        card.Evidence = new List<string> { "https://github.com/org/repo/pull/42" };

        JournalStore.SaveToFile(tempFile, cards);
        var loaded = JournalStore.LoadFromFile(tempFile);
        Assert(loaded.Count == 1 && loaded[0].Published && loaded[0].Tags.Count == 2, "Roundtrip mismatch");

        var fileName = JournalStore.BuildAdrFileName(loaded[0]);
        Assert(fileName == "0004-guardar-fechas-en-utc.md", $"Unexpected ADR filename: {fileName}");
        var md = JournalStore.BuildAdrMarkdown(loaded[0]);
        Assert(md.Contains("- **Etiquetas**: arquitectura, fechas"), "ADR missing tags");
        Assert(md.Contains("https://github.com/org/repo/pull/42"), "ADR missing evidence");
    }
    finally
    {
        if (File.Exists(tempFile)) File.Delete(tempFile);
    }
});

Test("DpapiHelper Protect/Unprotect roundtrip", () =>
{
    var cipher = DpapiHelper.Protect("token-secreto-123");
    Assert(cipher.StartsWith("dpapi:"), "Expected dpapi prefix");
    Assert(DpapiHelper.Unprotect(cipher) == "token-secreto-123", "Roundtrip mismatch");
});

Console.WriteLine($"C# tests: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
