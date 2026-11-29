using System.Net.Mail;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using JobPilot.Api.Models.Resume;

namespace JobPilot.Api.Services;

public class WordDocumentService
{
    public byte[] Generate(GeneratedResume resume)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = document.AddMainDocumentPart();
            var styles = main.AddNewPart<StyleDefinitionsPart>();
            styles.Styles = new Styles(
                Style("Normal", "Normal", "22", after: "28", isDefault: true),
                Style("Title", "Title", "35", after: "34", bold: true, keepNext: true),
                Style("ResumeHeadline", "Resume headline", "24", after: "36", bold: true, keepNext: true),
                Style("Heading1", "heading 1", "22", before: "100", after: "32", bold: true, keepNext: true, heading: true),
                Style("ResumeRole", "Resume role", "22", before: "54", after: "20", bold: true, keepNext: true));
            AddList(main);
            var body = new Body();
            main.Document = new Document(body);
            AddParagraph(body, resume.FullName, "Title");
            AddParagraph(body, resume.ProfessionalTitle, "ResumeHeadline");
            AddContact(main, body, resume);

            if (!string.IsNullOrWhiteSpace(resume.ProfessionalSummary))
            {
                AddParagraph(body, "PROFESSIONAL SUMMARY", "Heading1");
                AddParagraph(body, resume.ProfessionalSummary);
            }
            var skills = (resume.TechnicalSkills ?? []).Where(HasText).ToArray();
            if (skills.Length > 0)
            {
                AddParagraph(body, "TECHNICAL SKILLS", "Heading1");
                var categories = resume.SkillCategories ?? [];
                if (categories.Count == 0)
                    AddParagraph(body, string.Join(", ", skills));
                else
                {
                    foreach (var group in skills.GroupBy(skill => categories.GetValueOrDefault(skill, "Additional skills")))
                    {
                        body.Append(new Paragraph(new Run(new RunProperties(new Bold()), TextFor(group.Key + ": ")),
                            new Run(TextFor(string.Join(", ", group)))));
                    }
                }
            }
            if (resume.Experiences.Count > 0)
            {
                AddParagraph(body, "PROFESSIONAL EXPERIENCE", "Heading1");
                foreach (var role in resume.Experiences)
                {
                    var period = string.Join(" – ", new[] { role.StartDate, role.EndDate }.Where(HasText));
                    var title = string.Join(" | ", new[] { role.Position, role.Company, period }.Where(HasText));
                    if (role.Highlights.Any(HasText))
                        AddParagraph(body, title, "ResumeRole");
                    else if (HasText(title))
                        body.Append(new Paragraph(new ParagraphProperties(new SpacingBetweenLines { Before = "35", After = "28" }),
                            new Run(new RunProperties(new Bold()), TextFor(title))));
                    foreach (var bullet in role.Highlights.Where(HasText))
                        AddBullet(body, bullet);
                }
            }
            AddSection(body, "PROJECTS", resume.Projects, bullets: true);
            AddSection(body, "EDUCATION", resume.Education);
            AddSection(body, "CERTIFICATIONS", resume.Certifications);
            body.Append(new SectionProperties(
                new PageSize { Width = 12240U, Height = 15840U },
                new PageMargin { Top = 720, Bottom = 720, Left = 900U, Right = 900U, Header = 300U, Footer = 300U, Gutter = 0U }));
            main.Document.Save();
        }
        return stream.ToArray();
    }

    private static Style Style(string id, string label, string size, string before = "0", string after = "0",
        bool bold = false, bool keepNext = false, bool heading = false, bool isDefault = false)
    {
        var paragraph = new StyleParagraphProperties();
        if (keepNext)
            paragraph.Append(new KeepNext());
        paragraph.Append(new SpacingBetweenLines { Before = before, After = after, Line = "240", LineRule = LineSpacingRuleValues.Auto });
        if (heading)
            paragraph.Append(new OutlineLevel { Val = 0 });
        var run = new StyleRunProperties(new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Calibri" });
        if (bold)
            run.Append(new Bold());
        run.Append(new FontSize { Val = size });
        var style = new Style(new StyleName { Val = label }) { Type = StyleValues.Paragraph, StyleId = id };
        if (isDefault)
            style.Default = true;
        if (!isDefault)
            style.Append(new BasedOn { Val = "Normal" });
        style.Append(paragraph, run);
        return style;
    }

    private static void AddList(MainDocumentPart main)
    {
        var numbering = main.AddNewPart<NumberingDefinitionsPart>();
        numbering.Numbering = new Numbering(
            new AbstractNum(
                new MultiLevelType { Val = MultiLevelValues.SingleLevel },
                new Level(new StartNumberingValue { Val = 1 }, new NumberingFormat { Val = NumberFormatValues.Bullet },
                    new LevelText { Val = "•" }, new LevelJustification { Val = LevelJustificationValues.Left },
                    new PreviousParagraphProperties(new Indentation { Left = "235", Hanging = "165" }))
                { LevelIndex = 0 }) { AbstractNumberId = 1 },
            new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });
    }

    private static void AddContact(MainDocumentPart main, Body body, GeneratedResume resume)
    {
        var fields = new (string? Label, Uri? Link)[]
        {
            (resume.Location, null), (resume.Phone, null),
            (resume.Email, MailAddress.TryCreate(resume.Email, out var email) && email.Address == resume.Email &&
                Uri.TryCreate("mailto:" + email.Address, UriKind.Absolute, out var mailto) ? mailto : null),
            (resume.LinkedIn, Uri.TryCreate(resume.LinkedIn, UriKind.Absolute, out var website) &&
                website.Scheme is ("http" or "https") ? website : null)
        };
        var items = fields.Where(item => HasText(item.Label)).ToArray();
        if (items.Length == 0)
            return;
        var paragraph = new Paragraph(new ParagraphProperties(new KeepNext()));
        for (var index = 0; index < items.Length; index++)
        {
            var (label, link) = items[index];
            if (index > 0)
                paragraph.Append(new Run(TextFor(" | ")));
            if (link is null)
                paragraph.Append(new Run(TextFor(label!)));
            else
            {
                var relationship = main.AddHyperlinkRelationship(link, true);
                paragraph.Append(new Hyperlink(new Run(new RunProperties(new Underline { Val = UnderlineValues.Single }),
                    TextFor(label!))) { Id = relationship.Id });
            }
        }
        body.Append(paragraph);
    }

    private static void AddSection(Body body, string heading, IEnumerable<string>? values, bool bullets = false)
    {
        var items = (values ?? []).Where(HasText).ToArray();
        if (items.Length == 0)
            return;
        AddParagraph(body, heading, "Heading1");
        foreach (var item in items)
        {
            if (bullets)
                AddBullet(body, item);
            else
                AddParagraph(body, item);
        }
    }

    private static void AddParagraph(Body body, string? text, string style = "Normal")
    {
        if (HasText(text))
            body.Append(new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = style }), new Run(TextFor(text!))));
    }

    private static void AddBullet(Body body, string text) =>
        body.Append(new Paragraph(new ParagraphProperties(new KeepLines(),
            new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 })), new Run(TextFor(text))));

    private static bool HasText(string? text) => !string.IsNullOrWhiteSpace(text);
    private static Text TextFor(string value) => new(value) { Space = SpaceProcessingModeValues.Preserve };
}
