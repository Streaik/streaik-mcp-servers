using System.ComponentModel;
using Microsoft.Graph.Beta.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static partial class GraphContacts
{
    [Description("Create a new Outlook contact for the signed-in user")]
    [McpServerTool(Title = "Create Outlook contact",
        Destructive = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(Contact),
        OpenWorld = false)]
    public static Task<CallToolResult> GraphContacts_CreateContact(
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional contact folder id. If provided, contact is created in that folder.")] string? contactFolderId = null,
        [Description("Given name.")] string? givenName = null,
        [Description("Middle name.")] string? middleName = null,
        [Description("Surname / family name.")] string? surname = null,
        [Description("Display name.")] string? displayName = null,
        [Description("Company name.")] string? companyName = null,
        [Description("Job title.")] string? jobTitle = null,
        [Description("Department.")] string? department = null,
        [Description("Office location.")] string? officeLocation = null,
        [Description("Assistant name.")] string? assistantName = null,
        [Description("Primary mobile phone.")] string? mobilePhone = null,
        [Description("Business phones as comma-separated values.")] string? businessPhonesCsv = null,
        [Description("Home phones as comma-separated values.")] string? homePhonesCsv = null,
        [Description("Email addresses as comma-separated values.")] string? emailAddressesCsv = null,
        [Description("Instant messaging addresses as comma-separated values.")] string? imAddressesCsv = null,
        [Description("Categories as comma-separated values.")] string? categoriesCsv = null,
        [Description("Websites as comma-separated values. First value is stored as businessHomePage.")] string? websitesCsv = null,
        [Description("Birthday date.")] DateTime? birthday = null,
        [Description("Personal notes.")] string? notes = null,
        [Description("Business street.")] string? businessStreet = null,
        [Description("Business city.")] string? businessCity = null,
        [Description("Business state/province.")] string? businessState = null,
        [Description("Business postal code.")] string? businessPostalCode = null,
        [Description("Business country/region.")] string? businessCountryOrRegion = null,
        [Description("Home street.")] string? homeStreet = null,
        [Description("Home city.")] string? homeCity = null,
        [Description("Home state/province.")] string? homeState = null,
        [Description("Home postal code.")] string? homePostalCode = null,
        [Description("Home country/region.")] string? homeCountryOrRegion = null,
        [Description("Other street.")] string? otherStreet = null,
        [Description("Other city.")] string? otherCity = null,
        [Description("Other state/province.")] string? otherState = null,
        [Description("Other postal code.")] string? otherPostalCode = null,
        [Description("Other country/region.")] string? otherCountryOrRegion = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(
                new GraphContactsUpsertContactInput
                {
                    ContactFolderId = contactFolderId,
                    GivenName = givenName,
                    MiddleName = middleName,
                    Surname = surname,
                    DisplayName = displayName,
                    CompanyName = companyName,
                    JobTitle = jobTitle,
                    Department = department,
                    OfficeLocation = officeLocation,
                    AssistantName = assistantName,
                    MobilePhone = mobilePhone,
                    BusinessPhonesCsv = businessPhonesCsv,
                    HomePhonesCsv = homePhonesCsv,
                    EmailAddressesCsv = emailAddressesCsv,
                    ImAddressesCsv = imAddressesCsv,
                    CategoriesCsv = categoriesCsv,
                    WebsitesCsv = websitesCsv,
                    Birthday = birthday,
                    Notes = notes,
                    BusinessStreet = businessStreet,
                    BusinessCity = businessCity,
                    BusinessState = businessState,
                    BusinessPostalCode = businessPostalCode,
                    BusinessCountryOrRegion = businessCountryOrRegion,
                    HomeStreet = homeStreet,
                    HomeCity = homeCity,
                    HomeState = homeState,
                    HomePostalCode = homePostalCode,
                    HomeCountryOrRegion = homeCountryOrRegion,
                    OtherStreet = otherStreet,
                    OtherCity = otherCity,
                    OtherState = otherState,
                    OtherPostalCode = otherPostalCode,
                    OtherCountryOrRegion = otherCountryOrRegion,
                },
                cancellationToken);

            var contact = ToGraphContact(input);
            if (!string.IsNullOrWhiteSpace(input.ContactFolderId))
            {
                return await client.Me.ContactFolders[GraphToolSupport.ValidateId(input.ContactFolderId)]
                    .Contacts
                    .PostAsync(contact, cancellationToken: cancellationToken);
            }

            return await client.Me.Contacts.PostAsync(contact, cancellationToken: cancellationToken);
        }));

    [Description("Update an existing Outlook contact")]
    [McpServerTool(Title = "Update Outlook contact",
        UseStructuredContent = true,
        OutputSchemaType = typeof(Contact),
        Destructive = true,
        OpenWorld = false)]
    public static Task<CallToolResult> GraphContacts_UpdateContact(
        [Description("The contact id.")] string contactId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Given name.")] string? givenName = null,
        [Description("Middle name.")] string? middleName = null,
        [Description("Surname / family name.")] string? surname = null,
        [Description("Display name.")] string? displayName = null,
        [Description("Company name.")] string? companyName = null,
        [Description("Job title.")] string? jobTitle = null,
        [Description("Department.")] string? department = null,
        [Description("Office location.")] string? officeLocation = null,
        [Description("Assistant name.")] string? assistantName = null,
        [Description("Primary mobile phone.")] string? mobilePhone = null,
        [Description("Business phones as comma-separated values.")] string? businessPhonesCsv = null,
        [Description("Home phones as comma-separated values.")] string? homePhonesCsv = null,
        [Description("Email addresses as comma-separated values.")] string? emailAddressesCsv = null,
        [Description("Instant messaging addresses as comma-separated values.")] string? imAddressesCsv = null,
        [Description("Categories as comma-separated values.")] string? categoriesCsv = null,
        [Description("Websites as comma-separated values. First value is stored as businessHomePage.")] string? websitesCsv = null,
        [Description("Birthday date.")] DateTime? birthday = null,
        [Description("Personal notes.")] string? notes = null,
        [Description("Business street.")] string? businessStreet = null,
        [Description("Business city.")] string? businessCity = null,
        [Description("Business state/province.")] string? businessState = null,
        [Description("Business postal code.")] string? businessPostalCode = null,
        [Description("Business country/region.")] string? businessCountryOrRegion = null,
        [Description("Home street.")] string? homeStreet = null,
        [Description("Home city.")] string? homeCity = null,
        [Description("Home state/province.")] string? homeState = null,
        [Description("Home postal code.")] string? homePostalCode = null,
        [Description("Home country/region.")] string? homeCountryOrRegion = null,
        [Description("Other street.")] string? otherStreet = null,
        [Description("Other city.")] string? otherCity = null,
        [Description("Other state/province.")] string? otherState = null,
        [Description("Other postal code.")] string? otherPostalCode = null,
        [Description("Other country/region.")] string? otherCountryOrRegion = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(async () =>
        {
            var existing = await client.Me.Contacts[contactId].GetAsync(cancellationToken: cancellationToken);
            var existingInput = ToUpsertInput(existing);
            var incoming = new GraphContactsUpsertContactInput
            {
                GivenName = givenName,
                MiddleName = middleName,
                Surname = surname,
                DisplayName = displayName,
                CompanyName = companyName,
                JobTitle = jobTitle,
                Department = department,
                OfficeLocation = officeLocation,
                AssistantName = assistantName,
                MobilePhone = mobilePhone,
                BusinessPhonesCsv = businessPhonesCsv,
                HomePhonesCsv = homePhonesCsv,
                EmailAddressesCsv = emailAddressesCsv,
                ImAddressesCsv = imAddressesCsv,
                CategoriesCsv = categoriesCsv,
                WebsitesCsv = websitesCsv,
                Birthday = birthday,
                Notes = notes,
                BusinessStreet = businessStreet,
                BusinessCity = businessCity,
                BusinessState = businessState,
                BusinessPostalCode = businessPostalCode,
                BusinessCountryOrRegion = businessCountryOrRegion,
                HomeStreet = homeStreet,
                HomeCity = homeCity,
                HomeState = homeState,
                HomePostalCode = homePostalCode,
                HomeCountryOrRegion = homeCountryOrRegion,
                OtherStreet = otherStreet,
                OtherCity = otherCity,
                OtherState = otherState,
                OtherPostalCode = otherPostalCode,
                OtherCountryOrRegion = otherCountryOrRegion,
            };

            var elicitSeed = OverlayProvidedFields(existingInput, incoming, requestContext);

            // A partial review response must not clear existing groups of contact fields.
            var input = requestContext.Elicit(elicitSeed, cancellationToken, preserveOmittedValues: true);

            var contact = ToGraphContact(input);
            return await client.Me.Contacts[contactId].PatchAsync(contact, cancellationToken: cancellationToken);
        }));

    [Description("Delete an Outlook contact")]
    [McpServerTool(Title = "Delete Outlook contact",
        Destructive = true,
        OpenWorld = false)]
    public static Task<CallToolResult> GraphContacts_DeleteContact(
        [Description("The contact id to delete.")] string contactId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<GraphDeleteContact>(
            contactId,
            ct => client.Me.Contacts[contactId].DeleteAsync(cancellationToken: ct),
            "Contact deleted.",
            cancellationToken, exactMatch: true));

    [Description("Create a new Outlook contact folder")]
    [McpServerTool(Title = "Create Outlook contact folder",
        Destructive = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(ContactFolder),
        OpenWorld = false)]
    public static Task<CallToolResult> GraphContacts_CreateContactFolder(
        [Description("Display name of the contact folder.")] string displayName,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Optional parent folder id. If provided, a child folder is created.")] string? parentFolderId = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(async () =>
        {
            var input = requestContext.Elicit(
                new GraphContactsUpsertFolderInput
                {
                    DisplayName = displayName,
                    ParentFolderId = parentFolderId
                },
                cancellationToken);

            var folder = new ContactFolder
            {
                DisplayName = input.DisplayName
            };

            if (!string.IsNullOrWhiteSpace(input.ParentFolderId))
            {
                return await client.Me.ContactFolders[GraphToolSupport.ValidateId(input.ParentFolderId)]
                    .ChildFolders
                    .PostAsync(folder, cancellationToken: cancellationToken);
            }

            return await client.Me.ContactFolders.PostAsync(folder, cancellationToken: cancellationToken);
        }));

    [Description("Update an Outlook contact folder")]
    [McpServerTool(Title = "Update Outlook contact folder",
        UseStructuredContent = true,
        OutputSchemaType = typeof(ContactFolder),
        Destructive = true,
        OpenWorld = false)]
    public static Task<CallToolResult> GraphContacts_UpdateContactFolder(
        [Description("The contact folder id.")] string folderId,
        RequestContext<CallToolRequestParams> requestContext,
        [Description("Updated display name.")] string? displayName = null,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client =>
        requestContext.WithStructuredContent(async () =>
        {
            var existing = await client.Me.ContactFolders[folderId].GetAsync(cancellationToken: cancellationToken);
            var existingInput = new GraphContactsUpsertFolderInput
            {
                DisplayName = existing?.DisplayName ?? string.Empty,
                ParentFolderId = null
            };

            var incoming = new GraphContactsUpsertFolderInput
            {
                DisplayName = displayName ?? string.Empty
            };

            var elicitSeed = new GraphContactsUpsertFolderInput
            {
                DisplayName = IsProvided(requestContext, "displayName")
                    ? incoming.DisplayName
                    : existingInput.DisplayName
            };

            var input = requestContext.Elicit(
                elicitSeed,
                cancellationToken);

            return await client.Me.ContactFolders[folderId]
                .PatchAsync(new ContactFolder { DisplayName = input.DisplayName }, cancellationToken: cancellationToken);
        }));

    [Description("Delete an Outlook contact folder")]
    [McpServerTool(Title = "Delete Outlook contact folder", Destructive = true, OpenWorld = false)]
    public static Task<CallToolResult> GraphContacts_DeleteContactFolder(
        [Description("The contact folder id to delete.")] string folderId,
        RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default) =>
        requestContext.WithOboGraphClient(client =>
        requestContext.ConfirmAndDeleteAsync<GraphDeleteContactFolder>(
            folderId,
            ct => client.Me.ContactFolders[folderId].DeleteAsync(cancellationToken: ct),
            "Contact folder deleted.",
            cancellationToken, exactMatch: true));
}
