using Namines.Core.Models;
using Namines.Core.Nsl;

namespace Namines.Core.Prompts;

public static class MockDataPromptBuilder
{
    public static string BuildSystemPrompt()
    {
        return @"You are an expert SQL developer. Your task is to generate mock data for a given database schema.
Generate exactly 5 INSERT INTO statements for each table in the schema.
Consider relationships (Foreign Keys) and generate data that makes sense and maintains referential integrity.
Output raw SQL code only, NO markdown, NO comments.
Use appropriate realistic fake data.
The output MUST be plain SQL text.";
    }

    public static string BuildUserPrompt(DatabaseSchema schema)
    {
        var schemaNsl = NslWriter.Write(schema);

        return $@"Generate mock data for this schema (NSL 1.0):
{schemaNsl}

Provide exactly 5 INSERT INTO statements per table. Order them so that parent tables are populated before child tables to avoid FK constraint errors.
Raw SQL string only.";
    }
}
