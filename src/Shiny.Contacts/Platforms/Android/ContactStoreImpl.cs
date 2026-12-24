using Android.Content;
using Android.Database;
using Android.Provider;
using Shiny.Contacts.Internals;
using Application = Android.App.Application;
using CommonColumns = Android.Provider.ContactsContract.CommonDataKinds;
using RawContactsColumns = Android.Provider.ContactsContract.RawContacts;
using DataColumns = Android.Provider.ContactsContract.Data;

namespace Shiny.Contacts;

public class ContactStoreImpl(AndroidPlatform platform) : IContactStore
{
    static ContentResolver Resolver => Application.Context.ContentResolver!;

    readonly object changedLock = new();
    EventHandler? changed;
    ChangeObserver? changeObserver;

    public event EventHandler? Changed
    {
        add
        {
            lock (this.changedLock)
            {
                this.changed += value;
                if (this.changeObserver != null)
                    return;

                // The provider root with descendants covers contacts, raw contacts and their data rows.
                var observer = new ChangeObserver(() => this.changed?.Invoke(this, EventArgs.Empty));
                try
                {
                    Resolver.RegisterContentObserver(ContactsContract.AuthorityUri!, true, observer);
                    this.changeObserver = observer;
                }
                catch (Java.Lang.SecurityException)
                {
                    // No contacts permission yet - the next subscription tries again.
                    observer.Dispose();
                }
            }
        }
        remove
        {
            lock (this.changedLock)
            {
                this.changed -= value;
                if (this.changed == null && this.changeObserver != null)
                {
                    Resolver.UnregisterContentObserver(this.changeObserver);
                    this.changeObserver.Dispose();
                    this.changeObserver = null;
                }
            }
        }
    }

    // A null handler delivers OnChange on a binder thread.
    sealed class ChangeObserver(Action onChange) : ContentObserver(null)
    {
        public override void OnChange(bool selfChange) => onChange();
    }

    public AccessState GetCurrentAccess()
    {
        var read = Application.Context.CheckSelfPermission(Android.Manifest.Permission.ReadContacts) == Android.Content.PM.Permission.Granted;
        var write = Application.Context.CheckSelfPermission(Android.Manifest.Permission.WriteContacts) == Android.Content.PM.Permission.Granted;

        if (read && write)
            return AccessState.Available;

        return read || write ? AccessState.Restricted : AccessState.Denied;
    }

    public async Task<AccessState> RequestAccess(CancellationToken ct = default)
    {
        var result = await platform
            .RequestPermissions(ct, Android.Manifest.Permission.ReadContacts, Android.Manifest.Permission.WriteContacts)
            .ConfigureAwait(false);

        var read = result.IsGranted(Android.Manifest.Permission.ReadContacts);
        var write = result.IsGranted(Android.Manifest.Permission.WriteContacts);

        if (read && write)
            return AccessState.Available;

        return read || write ? AccessState.Restricted : AccessState.Denied;
    }

    public Task<IReadOnlyList<Contact>> GetAll(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var contacts = ReadContacts(null, null);
            return (IReadOnlyList<Contact>)contacts;
        }, ct);
    }

    public Task<Contact?> GetById(string contactId, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var contacts = ReadContacts(
                ContactsContract.Contacts.InterfaceConsts.Id + " = ?",
                new[] { contactId },
                includeFullPhoto: true
            );
            return contacts.Count > 0 ? contacts[0] : null;
        }, ct);
    }

    public ContactQuery Query()
        => new((descriptor, ct) => Task.Run(() => ExecuteQuery(descriptor), ct));

    public Task<string> Create(Contact contact, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var ops = new List<ContentProviderOperation>();
            var backRef = 0;

            // Insert raw contact
            ops.Add(ContentProviderOperation
                .NewInsert(RawContactsColumns.ContentUri)!
                .WithValue(RawContactsColumns.InterfaceConsts.AccountType, null)
                .WithValue(RawContactsColumns.InterfaceConsts.AccountName, null)
                .Build()!);

            // StructuredName
            AddStructuredNameInsert(ops, contact, backRef);

            // Nickname
            if (!string.IsNullOrWhiteSpace(contact.Nickname))
            {
                ops.Add(ContentProviderOperation
                    .NewInsert(DataColumns.ContentUri)!
                    .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
                    .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Nickname.ContentItemType)
                    .WithValue(CommonColumns.Nickname.Name, contact.Nickname)
                    .Build()!);
            }

            // Phones
            foreach (var phone in contact.Phones)
                AddPhoneInsert(ops, phone, backRef);

            // Emails
            foreach (var email in contact.Emails)
                AddEmailInsert(ops, email, backRef);

            // Addresses
            foreach (var address in contact.Addresses)
                AddAddressInsert(ops, address, backRef);

            // Organization
            if (contact.Organization != null)
                AddOrganizationInsert(ops, contact.Organization, backRef);

            // Note
            if (!string.IsNullOrWhiteSpace(contact.Note))
                AddNoteInsert(ops, contact.Note, backRef);

            // Dates
            foreach (var date in contact.Dates)
                AddDateInsert(ops, date, backRef);

            // Relationships
            foreach (var rel in contact.Relationships)
                AddRelationshipInsert(ops, rel, backRef);

            // Websites
            foreach (var website in contact.Websites)
                AddWebsiteInsert(ops, website, backRef);

            // Photo
            if (contact.Photo != null && contact.Photo.Length > 0)
                AddPhotoInsert(ops, contact.Photo, backRef);

            var results = Resolver.ApplyBatch(ContactsContract.Authority, ops)!;
            var rawContactUri = results[0]!.Uri!;
            var rawContactId = ContentUris.ParseId(rawContactUri);

            // Resolve the aggregate contact ID from the raw contact
            using var cursor = Resolver.Query(
                RawContactsColumns.ContentUri,
                new[] { RawContactsColumns.InterfaceConsts.ContactId },
                RawContactsColumns.InterfaceConsts.Id + " = ?",
                new[] { rawContactId.ToString() },
                null
            );

            if (cursor != null && cursor.MoveToFirst())
            {
                var contactId = cursor.GetLong(0);
                return contactId.ToString();
            }

            return rawContactId.ToString();
        }, ct);
    }

    public Task Update(Contact contact, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(contact.Id))
                throw new ArgumentException("Contact.Id is required for update");

            // A contact can aggregate several raw contacts (e.g. a Google, a WhatsApp and a local one), and reads merge
            // all of them. Each value is therefore written back to the row it was read from, changing only the columns
            // the model carries - deleting and re-inserting would drop what the model does not hold (phonetic names,
            // PO box, the default number, types outside the enums) and move values into another app's raw contact.
            var rawContactIds = GetRawContactIds(contact.Id);
            if (rawContactIds.Count == 0)
                throw new InvalidOperationException($"No raw contact found for contact ID {contact.Id}");

            // new values go to the raw contact least likely to be rewritten by another app's sync adapter
            var targetRawContactId = PickWritableRawContact(rawContactIds);
            var rawArgs = rawContactIds.Select(x => x.ToString()).ToArray();
            var rawIn = DataColumns.InterfaceConsts.RawContactId + " IN (" + string.Join(",", rawArgs.Select(_ => "?")) + ")";
            var rows = ReadExistingRows(rawIn, rawArgs);

            var ops = new List<ContentProviderOperation>();

            // single values: every existing row is brought to the model's value (reads take any of them)
            ReconcileSingle(ops, Rows(rows, CommonColumns.StructuredName.ContentItemType), contact, targetRawContactId, NameChanges, AddStructuredNameInsertDirect);
            ReconcileSingle(ops, Rows(rows, CommonColumns.Nickname.ContentItemType), string.IsNullOrWhiteSpace(contact.Nickname) ? null : contact.Nickname, targetRawContactId,
                (nick, row) => Changes(row, (1, nick)),
                (o, nick, raw) => o.Add(Insert(raw, CommonColumns.Nickname.ContentItemType).WithValue(CommonColumns.Nickname.Name, nick).Build()!));
            ReconcileSingle(ops, Rows(rows, CommonColumns.Organization.ContentItemType), contact.Organization, targetRawContactId,
                (org, row) => Changes(row, (1, org.Company), (4, org.Title), (5, org.Department)),
                AddOrganizationInsertDirect);
            ReconcileSingle(ops, Rows(rows, CommonColumns.Note.ContentItemType), string.IsNullOrWhiteSpace(contact.Note) ? null : contact.Note, targetRawContactId,
                (note, row) => Changes(row, (1, note)),
                AddNoteInsertDirect);

            // multi values: matched to the rows they came from
            Reconcile(ops, Rows(rows, CommonColumns.Phone.ContentItemType), contact.Phones, targetRawContactId,
                x => RowReconciler.Key(x.Number), r => RowReconciler.Key(r[1]),
                (x, r) => Changes(r, (1, x.Number)).Concat(TypeChanges(r, FromAndroidPhoneType(r.Type) == x.Type, ToAndroidPhoneType(x.Type), x.Label)),
                AddPhoneInsertDirect);

            Reconcile(ops, Rows(rows, CommonColumns.Email.ContentItemType), contact.Emails, targetRawContactId,
                x => RowReconciler.Key(x.Address), r => RowReconciler.Key(r[1]),
                (x, r) => Changes(r, (1, x.Address)).Concat(TypeChanges(r, FromAndroidEmailType(r.Type) == x.Type, ToAndroidEmailType(x.Type), x.Label)),
                AddEmailInsertDirect);

            Reconcile(ops, Rows(rows, CommonColumns.StructuredPostal.ContentItemType), contact.Addresses, targetRawContactId,
                x => RowReconciler.Key(x.Street, x.City, x.State, x.PostalCode, x.Country), r => RowReconciler.Key(r[4], r[7], r[8], r[9], r[10]),
                (x, r) => Changes(r, (4, x.Street), (7, x.City), (8, x.State), (9, x.PostalCode), (10, x.Country))
                    .Concat(TypeChanges(r, FromAndroidAddressType(r.Type) == x.Type, ToAndroidAddressType(x.Type), x.Label)),
                AddAddressInsertDirect);

            // only the dates this store could read take part; a value in a format it cannot parse never reached the
            // Contact, so it is left alone rather than deleted
            Reconcile(ops, Rows(rows, CommonColumns.Event.ContentItemType).Where(r => ContactDates.Parse(r[1]) != null).ToList(), contact.Dates, targetRawContactId,
                x => ContactDates.Format(x.Date), r => ContactDates.Format(ContactDates.Parse(r[1])!.Value),
                (x, r) => DateChanges(r, x.Date)
                    .Concat(TypeChanges(r, FromAndroidEventType(r.Type) == x.Type, ToAndroidEventType(x.Type), x.Label)),
                AddDateInsertDirect);

            Reconcile(ops, Rows(rows, CommonColumns.Relation.ContentItemType), contact.Relationships, targetRawContactId,
                x => RowReconciler.Key(x.Name), r => RowReconciler.Key(r[1]),
                (x, r) => Changes(r, (1, x.Name)).Concat(TypeChanges(r, FromAndroidRelationType(r.Type) == x.Type, ToAndroidRelationType(x.Type), x.Label)),
                AddRelationshipInsertDirect);

            Reconcile(ops, Rows(rows, CommonColumns.Website.ContentItemType), contact.Websites, targetRawContactId,
                x => RowReconciler.Key(x.Url), r => RowReconciler.Key(r[1]),
                (x, r) => Changes(r, (1, x.Url), (3, x.Label)),
                AddWebsiteInsertDirect);

            // Bulk reads only load the thumbnail, so a null Photo means "unchanged", not "remove the photo".
            if (contact.Photo != null && contact.Photo.Length > 0)
            {
                ops.Add(ContentProviderOperation
                    .NewDelete(DataColumns.ContentUri!)!
                    .WithSelection(
                        rawIn + " AND " + DataColumns.InterfaceConsts.Mimetype + " = ?",
                        rawArgs.Append(CommonColumns.Photo.ContentItemType).ToArray())!
                    .Build()!);

                AddPhotoInsertDirect(ops, contact.Photo, targetRawContactId);
            }

            if (ops.Count > 0)
                Resolver.ApplyBatch(ContactsContract.Authority, ops);
        }, ct);
    }

    // ── Update: row reconciliation ───────────────────────────────────

    /// <summary>A data row as stored: its id, raw contact, mimetype and data1..data10 (index 1-10).</summary>
    sealed class DataRow(long id, long rawContactId, string mimeType, string?[] data)
    {
        public long Id => id;
        public long RawContactId => rawContactId;
        public string MimeType => mimeType;
        public string? this[int column] => data[column];

        // data2 is the TYPE column for every typed kind
        public int Type => int.TryParse(data[2], out var type) ? type : 0;
    }

    static List<DataRow> ReadExistingRows(string rawIn, string[] rawArgs)
    {
        var mimeTypes = new[]
        {
            CommonColumns.StructuredName.ContentItemType,
            CommonColumns.Nickname.ContentItemType,
            CommonColumns.Phone.ContentItemType,
            CommonColumns.Email.ContentItemType,
            CommonColumns.StructuredPostal.ContentItemType,
            CommonColumns.Organization.ContentItemType,
            CommonColumns.Note.ContentItemType,
            CommonColumns.Event.ContentItemType,
            CommonColumns.Relation.ContentItemType,
            CommonColumns.Website.ContentItemType
        };

        var rows = new List<DataRow>();
        using var cursor = Resolver.Query(
            DataColumns.ContentUri!,
            [
                DataColumns.InterfaceConsts.Id,
                DataColumns.InterfaceConsts.RawContactId,
                DataColumns.InterfaceConsts.Mimetype,
                DataColumns.InterfaceConsts.Data1,
                DataColumns.InterfaceConsts.Data2,
                DataColumns.InterfaceConsts.Data3,
                DataColumns.InterfaceConsts.Data4,
                DataColumns.InterfaceConsts.Data5,
                DataColumns.InterfaceConsts.Data6,
                DataColumns.InterfaceConsts.Data7,
                DataColumns.InterfaceConsts.Data8,
                DataColumns.InterfaceConsts.Data9,
                DataColumns.InterfaceConsts.Data10
            ],
            rawIn + " AND " + DataColumns.InterfaceConsts.Mimetype + " IN (" + string.Join(",", mimeTypes.Select(_ => "?")) + ")",
            rawArgs.Concat(mimeTypes).ToArray(),
            DataColumns.InterfaceConsts.Id + " ASC"
        );
        if (cursor == null)
            return rows;

        while (cursor.MoveToNext())
        {
            var data = new string?[11];
            for (var i = 1; i <= 10; i++)
                data[i] = cursor.GetString(2 + i);

            rows.Add(new DataRow(cursor.GetLong(0), cursor.GetLong(1), cursor.GetString(2) ?? string.Empty, data));
        }
        return rows;
    }

    static List<DataRow> Rows(List<DataRow> rows, string mimeType)
        => rows.Where(x => x.MimeType == mimeType).ToList();

    /// <summary>
    /// The raw contact new values are inserted into: a local or Google one where there is one, as third-party sync
    /// adapters (WhatsApp, Signal, Exchange) rewrite their own raw contacts and would drop what was added there.
    /// </summary>
    static long PickWritableRawContact(List<long> rawContactIds)
    {
        var ranks = new Dictionary<long, int>();
        using (var cursor = Resolver.Query(
            RawContactsColumns.ContentUri!,
            [RawContactsColumns.InterfaceConsts.Id, RawContactsColumns.InterfaceConsts.AccountType],
            RawContactsColumns.InterfaceConsts.Id + " IN (" + string.Join(",", rawContactIds.Select(_ => "?")) + ")",
            rawContactIds.Select(x => x.ToString()).ToArray(),
            null))
        {
            while (cursor != null && cursor.MoveToNext())
                ranks[cursor.GetLong(0)] = RankAccountType(cursor.GetString(1));
        }

        return rawContactIds
            .OrderBy(x => ranks.TryGetValue(x, out var rank) ? rank : int.MaxValue)
            .ThenBy(x => x)
            .First();
    }

    static int RankAccountType(string? accountType)
    {
        if (string.IsNullOrEmpty(accountType))
            return 0; // the device's own (unsynced) contacts

        if (accountType == "com.google")
            return 1;

        // OEM device-local accounts (vnd.sec.contact.phone, com.android.localphone, ...)
        if (accountType.Contains("phone", StringComparison.OrdinalIgnoreCase) || accountType.Contains("local", StringComparison.OrdinalIgnoreCase))
            return 2;

        return 3;
    }

    static void Reconcile<T>(
        List<ContentProviderOperation> ops,
        List<DataRow> rows,
        IEnumerable<T> items,
        long targetRawContactId,
        Func<T, string> itemKey,
        Func<DataRow, string> rowKey,
        Func<T, DataRow, IEnumerable<(string Column, Java.Lang.Object? Value)>> changes,
        Action<List<ContentProviderOperation>, T, long> insert)
    {
        var plan = RowReconciler.Match(items, rows, itemKey, rowKey);

        foreach (var (item, row) in plan.Matched)
            AddUpdate(ops, row, changes(item, row));

        foreach (var item in plan.Inserts)
            insert(ops, item, targetRawContactId);

        foreach (var row in plan.Deletes)
            AddDelete(ops, row);
    }

    static void ReconcileSingle<T>(
        List<ContentProviderOperation> ops,
        List<DataRow> rows,
        T? item,
        long targetRawContactId,
        Func<T, DataRow, IEnumerable<(string Column, Java.Lang.Object? Value)>> changes,
        Action<List<ContentProviderOperation>, T, long> insert) where T : class
    {
        if (item == null)
        {
            foreach (var row in rows)
                AddDelete(ops, row);
        }
        else if (rows.Count == 0)
        {
            insert(ops, item, targetRawContactId);
        }
        else
        {
            foreach (var row in rows)
                AddUpdate(ops, row, changes(item, row));
        }
    }

    static void AddUpdate(List<ContentProviderOperation> ops, DataRow row, IEnumerable<(string Column, Java.Lang.Object? Value)> changes)
    {
        var list = changes.ToList();
        if (list.Count == 0)
            return;

        var builder = ContentProviderOperation
            .NewUpdate(DataColumns.ContentUri!)!
            .WithSelection(DataColumns.InterfaceConsts.Id + " = ?", [row.Id.ToString()])!;

        foreach (var (column, value) in list)
            builder = builder.WithValue(column, value)!;

        ops.Add(builder.Build()!);
    }

    static void AddDelete(List<ContentProviderOperation> ops, DataRow row)
        => ops.Add(ContentProviderOperation
            .NewDelete(DataColumns.ContentUri!)!
            .WithSelection(DataColumns.InterfaceConsts.Id + " = ?", [row.Id.ToString()])!
            .Build()!);

    static ContentProviderOperation.Builder Insert(long rawContactId, string mimeType)
        => ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)!
            .WithValue(DataColumns.InterfaceConsts.Mimetype, mimeType)!;

    static string DataColumn(int column) => "data" + column;

    static Java.Lang.Object? JavaString(string? value) => value == null ? null : new Java.Lang.String(value);

    /// <summary>The value columns whose stored text differs from the model's.</summary>
    static IEnumerable<(string Column, Java.Lang.Object? Value)> Changes(DataRow row, params (int Column, string? Value)[] values)
        => values
            .Where(x => !RowReconciler.Same(row[x.Column], x.Value))
            .Select(x => (DataColumn(x.Column), JavaString(x.Value)))
            .ToList();

    // compared as dates, so a row stored in another accepted format is not rewritten for nothing
    static IEnumerable<(string Column, Java.Lang.Object? Value)> DateChanges(DataRow row, DateOnly date)
    {
        var stored = ContactDates.Parse(row[1]);
        if (stored == date)
            return [];

        return [(DataColumn(1), JavaString(ContactDates.Format(date)))];
    }

    /// <summary>
    /// TYPE / LABEL, written only when the row does not already read as the model's type and label - so a type
    /// outside the enums (a work mobile, a domestic partner) that reads back unchanged keeps its stored value.
    /// </summary>
    static IEnumerable<(string Column, Java.Lang.Object? Value)> TypeChanges(DataRow row, bool sameType, int type, string? label)
    {
        if (sameType && RowReconciler.Same(row[3], label))
            return [];

        return [(DataColumn(2), new Java.Lang.Integer(type)), (DataColumn(3), JavaString(label))];
    }

    static IEnumerable<(string Column, Java.Lang.Object? Value)> NameChanges(Contact contact, DataRow row)
    {
        var partsChanged =
            !RowReconciler.Same(row[2], contact.GivenName) ||
            !RowReconciler.Same(row[3], contact.FamilyName) ||
            !RowReconciler.Same(row[4], contact.NamePrefix) ||
            !RowReconciler.Same(row[5], contact.MiddleName) ||
            !RowReconciler.Same(row[6], contact.NameSuffix);

        var displayName = StructuredDisplayName(contact);

        // the parts only - phonetic names (data7-9) are kept
        if (partsChanged)
        {
            return
            [
                (DataColumn(1), JavaString(displayName)),
                (DataColumn(2), JavaString(contact.GivenName)),
                (DataColumn(3), JavaString(contact.FamilyName)),
                (DataColumn(4), JavaString(contact.NamePrefix)),
                (DataColumn(5), JavaString(contact.MiddleName)),
                (DataColumn(6), JavaString(contact.NameSuffix))
            ];
        }

        // no parts at all: the display name is the whole name
        if (displayName != null && !RowReconciler.Same(row[1], displayName))
            return [(DataColumn(1), JavaString(displayName))];

        return [];
    }

    public Task Delete(string contactId, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var uri = ContentUris.WithAppendedId(ContactsContract.Contacts.ContentUri, long.Parse(contactId));
            Resolver.Delete(uri!, null, null);
        }, ct);
    }

    // ── Query execution ──────────────────────────────────────────────

    // SQLite before 3.32 (Android 11 and older) caps a statement at 999 bound variables.
    const int MaxSqlArgs = 500;

    IEnumerable<Contact> ExecuteQuery(ContactQueryDescriptor descriptor)
    {
        if (descriptor.Filters.Count == 0)
            return ReadContacts(null, null);

        // Each filter narrows to a set of contact ids, or null when it cannot be translated without risking a
        // miss. The query builder re-applies every filter in memory, so only a superset may come back from here.
        var sets = descriptor.Filters.Select(NarrowFilter).ToList();
        HashSet<string>? contactIds = null;

        if (descriptor.Match == ContactFilterMatch.Any)
        {
            if (sets.Any(x => x == null))
                return ReadContacts(null, null);

            contactIds = new HashSet<string>(sets.SelectMany(x => x!));
        }
        else
        {
            foreach (var set in sets.Where(x => x != null))
            {
                if (contactIds == null)
                    contactIds = set;
                else
                    contactIds.IntersectWith(set!);
            }
            if (contactIds == null)
                return ReadContacts(null, null);
        }

        var results = new List<Contact>();
        foreach (var chunk in contactIds.Chunk(MaxSqlArgs))
        {
            results.AddRange(ReadContacts(
                ContactsContract.Contacts.InterfaceConsts.Id + " IN (" + string.Join(",", chunk.Select(_ => "?")) + ")",
                chunk
            ));
        }
        return results;
    }

    HashSet<string>? NarrowFilter(ContactQueryFilter filter)
    {
        // SQLite LIKE only ignores case for ASCII - "élodie" would miss "Élodie", which the in-memory pass matches
        if (!filter.Value.All(char.IsAscii))
            return null;

        return filter.Field switch
        {
            ContactField.GivenName or
            ContactField.FamilyName or
            ContactField.MiddleName or
            ContactField.NamePrefix or
            ContactField.NameSuffix or
            ContactField.DisplayName or
            ContactField.Nickname => QueryByName(filter),
            ContactField.Phone => QueryByPhone(filter),
            ContactField.Email => QueryByEmail(filter),
            // no native column for this field (note/organization)
            _ => null
        };
    }

    HashSet<string> QueryByName(ContactQueryFilter filter)
    {
        var (op, val) = GetLikeArgs(filter.Operation, filter.Value);
        string column;

        switch (filter.Field)
        {
            case ContactField.GivenName:
                column = CommonColumns.StructuredName.GivenName;
                break;
            case ContactField.FamilyName:
                column = CommonColumns.StructuredName.FamilyName;
                break;
            case ContactField.MiddleName:
                column = CommonColumns.StructuredName.MiddleName;
                break;
            case ContactField.NamePrefix:
                column = CommonColumns.StructuredName.Prefix;
                break;
            case ContactField.NameSuffix:
                column = CommonColumns.StructuredName.Suffix;
                break;
            case ContactField.DisplayName:
                // a contact without a structured name (company-only, email-only) still has an aggregate display name
                var ids = QueryContactsDisplayName(op, val);
                ids.UnionWith(QueryDataTable(CommonColumns.StructuredName.ContentItemType, CommonColumns.StructuredName.DisplayName, op, val));
                return ids;
            case ContactField.Nickname:
                return QueryDataTable(
                    CommonColumns.Nickname.ContentItemType,
                    CommonColumns.Nickname.Name,
                    op,
                    val
                );
            default:
                return new HashSet<string>();
        }

        return QueryDataTable(
            CommonColumns.StructuredName.ContentItemType,
            column,
            op,
            val
        );
    }

    static HashSet<string> QueryContactsDisplayName(string op, string value)
    {
        var ids = new HashSet<string>();
        using var cursor = Resolver.Query(
            ContactsContract.Contacts.ContentUri!,
            new[] { ContactsContract.Contacts.InterfaceConsts.Id },
            ContactsContract.Contacts.InterfaceConsts.DisplayName + " " + op + " ?",
            new[] { value },
            null
        );

        if (cursor != null)
        {
            while (cursor.MoveToNext())
            {
                var id = cursor.GetString(0);
                if (id != null)
                    ids.Add(id);
            }
        }
        return ids;
    }

    HashSet<string> QueryDataTable(string mimeType, string column, string op, string value)
    {
        var ids = new HashSet<string>();
        var selection = DataColumns.InterfaceConsts.Mimetype + " = ? AND " + column + " " + op + " ?";
        var selectionArgs = new[] { mimeType, value };

        using var cursor = Resolver.Query(
            DataColumns.ContentUri!,
            new[] { DataColumns.InterfaceConsts.ContactId },
            selection,
            selectionArgs,
            null
        );

        if (cursor != null)
        {
            while (cursor.MoveToNext())
            {
                var id = cursor.GetString(0);
                if (id != null)
                    ids.Add(id);
            }
        }

        return ids;
    }

    HashSet<string> QueryByPhone(ContactQueryFilter filter)
    {
        var (op, val) = GetLikeArgs(filter.Operation, filter.Value);
        return QueryDataTable(
            CommonColumns.Phone.ContentItemType,
            CommonColumns.Phone.Number,
            op,
            val
        );
    }

    HashSet<string> QueryByEmail(ContactQueryFilter filter)
    {
        var (op, val) = GetLikeArgs(filter.Operation, filter.Value);
        return QueryDataTable(
            CommonColumns.Email.ContentItemType,
            CommonColumns.Email.InterfaceConsts.Data1,
            op,
            val
        );
    }

    // LIKE (rather than "=") even for Equals: "=" is case-sensitive, and the in-memory pass compares ignoring case.
    // Unescaped % and _ in the value only widen the match, which is fine for a superset.
    static (string Op, string Value) GetLikeArgs(ContactFilterOperation operation, string value)
    {
        return operation switch
        {
            ContactFilterOperation.Contains => ("LIKE", "%" + value + "%"),
            ContactFilterOperation.StartsWith => ("LIKE", value + "%"),
            ContactFilterOperation.EndsWith => ("LIKE", "%" + value),
            ContactFilterOperation.Equals => ("LIKE", value),
            _ => ("LIKE", "%" + value + "%")
        };
    }

    // ── Reading contacts ─────────────────────────────────────────────

    // includeFullPhoto: only single-contact reads (GetById) pull the full-resolution display photo.
    // Bulk reads (GetAll/Query) load thumbnails only — decoding every contact's full photo into a
    // byte[] at once spikes memory and can get the app OOM/jetsam-killed on devices with many
    // photo contacts. The full Photo remains available per-contact via GetById.
    List<Contact> ReadContacts(string? selection, string[]? selectionArgs, bool includeFullPhoto = false)
    {
        var contacts = new Dictionary<string, Contact>();

        // Step 1: Load contact stubs with display names
        using (var cursor = Resolver.Query(
            ContactsContract.Contacts.ContentUri,
            new[]
            {
                ContactsContract.Contacts.InterfaceConsts.Id,
                ContactsContract.Contacts.InterfaceConsts.DisplayName
            },
            selection,
            selectionArgs,
            null))
        {
            if (cursor != null)
            {
                var idIdx = cursor.GetColumnIndex(ContactsContract.Contacts.InterfaceConsts.Id);
                var nameIdx = cursor.GetColumnIndex(ContactsContract.Contacts.InterfaceConsts.DisplayName);

                while (cursor.MoveToNext())
                {
                    var id = cursor.GetString(idIdx);
                    if (id != null)
                    {
                        contacts[id] = new Contact
                        {
                            Id = id,
                            DisplayName = cursor.GetString(nameIdx) ?? string.Empty
                        };
                    }
                }
            }
        }

        if (contacts.Count == 0)
            return new List<Contact>();

        // Step 2: Load all data rows for these contacts, in chunks to stay under SQLite's bound-variable limit
        foreach (var contactIdList in contacts.Keys.Chunk(MaxSqlArgs))
            ReadDataRows(contacts, contactIdList);

        // Step 3: Load thumbnails (always) and the full-size photo (single-contact reads only)
        foreach (var kvp in contacts)
        {
            var contactUri = ContentUris.WithAppendedId(ContactsContract.Contacts.ContentUri, long.Parse(kvp.Key));
            if (contactUri != null)
            {
                // Thumbnail
                if (kvp.Value.Thumbnail == null)
                {
                    using var thumbStream = ContactsContract.Contacts.OpenContactPhotoInputStream(Resolver, contactUri, false);
                    if (thumbStream != null)
                    {
                        using var ms = new MemoryStream();
                        thumbStream.CopyTo(ms);
                        kvp.Value.Thumbnail = ms.ToArray();
                    }
                }

                // Full-size photo — only for single-contact reads to avoid bulk memory blow-up
                if (includeFullPhoto && kvp.Value.Photo == null)
                {
                    using var photoStream = ContactsContract.Contacts.OpenContactPhotoInputStream(Resolver, contactUri, true);
                    if (photoStream != null)
                    {
                        using var ms = new MemoryStream();
                        photoStream.CopyTo(ms);
                        kvp.Value.Photo = ms.ToArray();
                    }
                }
            }
        }

        return contacts.Values.ToList();
    }

    static void ReadDataRows(Dictionary<string, Contact> contacts, string[] contactIdList)
    {
        var placeholders = string.Join(",", contactIdList.Select(_ => "?"));
        var dataSelection = DataColumns.InterfaceConsts.ContactId + " IN (" + placeholders + ")";
        var dataArgs = contactIdList;

        using (var cursor = Resolver.Query(
            DataColumns.ContentUri,
            new[]
            {
                DataColumns.InterfaceConsts.ContactId,
                DataColumns.InterfaceConsts.Mimetype,
                DataColumns.InterfaceConsts.Data1,
                DataColumns.InterfaceConsts.Data2,
                DataColumns.InterfaceConsts.Data3,
                DataColumns.InterfaceConsts.Data4,
                DataColumns.InterfaceConsts.Data5,
                DataColumns.InterfaceConsts.Data6,
                DataColumns.InterfaceConsts.Data7,
                DataColumns.InterfaceConsts.Data8,
                DataColumns.InterfaceConsts.Data9,
                DataColumns.InterfaceConsts.Data10,
                DataColumns.InterfaceConsts.Data15
            },
            dataSelection,
            dataArgs,
            null))
        {
            if (cursor != null)
            {
                var contactIdIdx = cursor.GetColumnIndex(DataColumns.InterfaceConsts.ContactId);
                var mimeIdx = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Mimetype);
                var d1 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data1);
                var d2 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data2);
                var d3 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data3);
                var d4 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data4);
                var d5 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data5);
                var d6 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data6);
                var d7 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data7);
                var d8 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data8);
                var d9 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data9);
                var d10 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data10);
                var d15 = cursor.GetColumnIndex(DataColumns.InterfaceConsts.Data15);

                while (cursor.MoveToNext())
                {
                    var cid = cursor.GetString(contactIdIdx);
                    if (cid != null && contacts.TryGetValue(cid, out var contact))
                    {
                        var mime = cursor.GetString(mimeIdx);
                        switch (mime)
                        {
                            case CommonColumns.StructuredName.ContentItemType:
                                ReadStructuredName(cursor, contact, d1, d2, d3, d4, d5, d6);
                                break;

                            case CommonColumns.Nickname.ContentItemType:
                                contact.Nickname = cursor.GetString(d1);
                                break;

                            case CommonColumns.Phone.ContentItemType:
                                ReadPhone(cursor, contact, d1, d2, d3);
                                break;

                            case CommonColumns.Email.ContentItemType:
                                ReadEmail(cursor, contact, d1, d2, d3);
                                break;

                            case CommonColumns.StructuredPostal.ContentItemType:
                                ReadAddress(cursor, contact, d2, d3, d4, d7, d8, d9, d10);
                                break;

                            case CommonColumns.Organization.ContentItemType:
                                ReadOrganization(cursor, contact, d1, d4, d5);
                                break;

                            case CommonColumns.Note.ContentItemType:
                                contact.Note = cursor.GetString(d1);
                                break;

                            case CommonColumns.Event.ContentItemType:
                                ReadDate(cursor, contact, d1, d2, d3);
                                break;

                            case CommonColumns.Relation.ContentItemType:
                                ReadRelationship(cursor, contact, d1, d2, d3);
                                break;

                            case CommonColumns.Website.ContentItemType:
                                ReadWebsite(cursor, contact, d1, d3);
                                break;

                            case CommonColumns.Photo.ContentItemType:
                                ReadPhotoBlob(cursor, contact, d15);
                                break;
                        }
                    }
                }
            }
        }
    }

    // ── Data row readers ─────────────────────────────────────────────

    static void ReadStructuredName(ICursor cursor, Contact contact, int d1, int d2, int d3, int d4, int d5, int d6)
    {
        contact.DisplayName = cursor.GetString(d1) ?? contact.DisplayName;
        contact.GivenName = cursor.GetString(d2);
        contact.FamilyName = cursor.GetString(d3);
        contact.NamePrefix = cursor.GetString(d4);
        contact.MiddleName = cursor.GetString(d5);
        contact.NameSuffix = cursor.GetString(d6);
    }

    static void ReadPhone(ICursor cursor, Contact contact, int d1, int d2, int d3)
    {
        var number = cursor.GetString(d1);
        if (string.IsNullOrWhiteSpace(number)) return;

        var type = cursor.GetInt(d2);
        contact.Phones.Add(new ContactPhone
        {
            Number = number,
            Type = FromAndroidPhoneType(type),
            Label = cursor.GetString(d3)
        });
    }

    static void ReadEmail(ICursor cursor, Contact contact, int d1, int d2, int d3)
    {
        var address = cursor.GetString(d1);
        if (string.IsNullOrWhiteSpace(address)) return;

        var type = cursor.GetInt(d2);
        contact.Emails.Add(new ContactEmail
        {
            Address = address,
            Type = FromAndroidEmailType(type),
            Label = cursor.GetString(d3)
        });
    }

    static void ReadAddress(ICursor cursor, Contact contact, int d2, int d3, int d4, int d7, int d8, int d9, int d10)
    {
        contact.Addresses.Add(new ContactAddress
        {
            Street = cursor.GetString(d4),
            City = cursor.GetString(d7),
            State = cursor.GetString(d8),
            PostalCode = cursor.GetString(d9),
            Country = cursor.GetString(d10),
            Type = FromAndroidAddressType(cursor.GetInt(d2)),
            Label = cursor.GetString(d3)
        });
    }

    static void ReadOrganization(ICursor cursor, Contact contact, int d1, int d4, int d5)
    {
        contact.Organization = new ContactOrganization
        {
            Company = cursor.GetString(d1),
            Title = cursor.GetString(d4),
            Department = cursor.GetString(d5)
        };
    }

    static void ReadDate(ICursor cursor, Contact contact, int d1, int d2, int d3)
    {
        // yyyy-MM-dd, or --MM-dd when saved without a year (see ContactDate.HasYear)
        var date = ContactDates.Parse(cursor.GetString(d1));
        if (date == null) return;

        var type = cursor.GetInt(d2);
        contact.Dates.Add(new ContactDate
        {
            Date = date.Value,
            Type = FromAndroidEventType(type),
            Label = cursor.GetString(d3)
        });
    }

    static void ReadRelationship(ICursor cursor, Contact contact, int d1, int d2, int d3)
    {
        var name = cursor.GetString(d1);
        if (string.IsNullOrWhiteSpace(name)) return;

        var type = cursor.GetInt(d2);
        contact.Relationships.Add(new ContactRelationship
        {
            Name = name,
            Type = FromAndroidRelationType(type),
            Label = cursor.GetString(d3)
        });
    }

    static void ReadWebsite(ICursor cursor, Contact contact, int d1, int d3)
    {
        var url = cursor.GetString(d1);
        if (string.IsNullOrWhiteSpace(url)) return;

        contact.Websites.Add(new ContactWebsite
        {
            Url = url,
            Label = cursor.GetString(d3)
        });
    }

    static void ReadPhotoBlob(ICursor cursor, Contact contact, int d15)
    {
        var blob = cursor.GetBlob(d15);
        if (blob != null && blob.Length > 0)
            contact.Thumbnail = blob;
    }

    // ── Insert helpers (back-reference) ──────────────────────────────

    static void AddStructuredNameInsert(List<ContentProviderOperation> ops, Contact contact, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.StructuredName.ContentItemType)
            .WithValue(CommonColumns.StructuredName.DisplayName, StructuredDisplayName(contact))
            .WithValue(CommonColumns.StructuredName.GivenName, contact.GivenName)
            .WithValue(CommonColumns.StructuredName.FamilyName, contact.FamilyName)
            .WithValue(CommonColumns.StructuredName.MiddleName, contact.MiddleName)
            .WithValue(CommonColumns.StructuredName.Prefix, contact.NamePrefix)
            .WithValue(CommonColumns.StructuredName.Suffix, contact.NameSuffix)
            .Build()!);
    }

    static void AddPhoneInsert(List<ContentProviderOperation> ops, ContactPhone phone, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Phone.ContentItemType)
            .WithValue(CommonColumns.Phone.Number, phone.Number)
            .WithValue(CommonColumns.Phone.InterfaceConsts.Type, ToAndroidPhoneType(phone.Type))
            .WithValue(CommonColumns.Phone.InterfaceConsts.Label, phone.Label)
            .Build()!);
    }

    static void AddEmailInsert(List<ContentProviderOperation> ops, ContactEmail email, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Email.ContentItemType)
            .WithValue(CommonColumns.Email.InterfaceConsts.Data1, email.Address)
            .WithValue(CommonColumns.Email.InterfaceConsts.Type, ToAndroidEmailType(email.Type))
            .WithValue(CommonColumns.Email.InterfaceConsts.Label, email.Label)
            .Build()!);
    }

    static void AddAddressInsert(List<ContentProviderOperation> ops, ContactAddress address, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.StructuredPostal.ContentItemType)
            .WithValue(CommonColumns.StructuredPostal.Street, address.Street)
            .WithValue(CommonColumns.StructuredPostal.City, address.City)
            .WithValue(CommonColumns.StructuredPostal.Region, address.State)
            .WithValue(CommonColumns.StructuredPostal.Postcode, address.PostalCode)
            .WithValue(CommonColumns.StructuredPostal.Country, address.Country)
            .WithValue(CommonColumns.StructuredPostal.InterfaceConsts.Type, ToAndroidAddressType(address.Type))
            .WithValue(CommonColumns.StructuredPostal.InterfaceConsts.Label, address.Label)
            .Build()!);
    }

    static void AddOrganizationInsert(List<ContentProviderOperation> ops, ContactOrganization org, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Organization.ContentItemType)
            .WithValue(CommonColumns.Organization.Company, org.Company)
            .WithValue(CommonColumns.Organization.Title, org.Title)
            .WithValue(CommonColumns.Organization.Department, org.Department)
            .Build()!);
    }

    static void AddNoteInsert(List<ContentProviderOperation> ops, string note, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Note.ContentItemType)
            .WithValue(CommonColumns.Note.InterfaceConsts.Data1, note)
            .Build()!);
    }

    static void AddDateInsert(List<ContentProviderOperation> ops, ContactDate date, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Event.ContentItemType)
            .WithValue(CommonColumns.Event.StartDate, ContactDates.Format(date.Date))
            .WithValue(CommonColumns.Event.InterfaceConsts.Type, ToAndroidEventType(date.Type))
            .WithValue(CommonColumns.Event.InterfaceConsts.Label, date.Label)
            .Build()!);
    }

    static void AddRelationshipInsert(List<ContentProviderOperation> ops, ContactRelationship rel, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Relation.ContentItemType)
            .WithValue(CommonColumns.Relation.InterfaceConsts.Data1, rel.Name)
            .WithValue(CommonColumns.Relation.InterfaceConsts.Type, ToAndroidRelationType(rel.Type))
            .WithValue(CommonColumns.Relation.InterfaceConsts.Label, rel.Label)
            .Build()!);
    }

    static void AddWebsiteInsert(List<ContentProviderOperation> ops, ContactWebsite website, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Website.ContentItemType)
            .WithValue(CommonColumns.Website.InterfaceConsts.Data1, website.Url)
            .WithValue(CommonColumns.Website.InterfaceConsts.Label, website.Label)
            .Build()!);
    }

    static void AddPhotoInsert(List<ContentProviderOperation> ops, byte[] photo, int backRef)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValueBackReference(DataColumns.InterfaceConsts.RawContactId, backRef)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Photo.ContentItemType)
            .WithValue(CommonColumns.Photo.InterfaceConsts.Data15, photo)
            .Build()!);
    }

    // ── Insert helpers (direct raw contact ID for updates) ───────────

    static void AddStructuredNameInsertDirect(List<ContentProviderOperation> ops, Contact contact, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.StructuredName.ContentItemType)
            .WithValue(CommonColumns.StructuredName.DisplayName, StructuredDisplayName(contact))
            .WithValue(CommonColumns.StructuredName.GivenName, contact.GivenName)
            .WithValue(CommonColumns.StructuredName.FamilyName, contact.FamilyName)
            .WithValue(CommonColumns.StructuredName.MiddleName, contact.MiddleName)
            .WithValue(CommonColumns.StructuredName.Prefix, contact.NamePrefix)
            .WithValue(CommonColumns.StructuredName.Suffix, contact.NameSuffix)
            .Build()!);
    }

    static void AddPhoneInsertDirect(List<ContentProviderOperation> ops, ContactPhone phone, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Phone.ContentItemType)
            .WithValue(CommonColumns.Phone.Number, phone.Number)
            .WithValue(CommonColumns.Phone.InterfaceConsts.Type, ToAndroidPhoneType(phone.Type))
            .WithValue(CommonColumns.Phone.InterfaceConsts.Label, phone.Label)
            .Build()!);
    }

    static void AddEmailInsertDirect(List<ContentProviderOperation> ops, ContactEmail email, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Email.ContentItemType)
            .WithValue(CommonColumns.Email.InterfaceConsts.Data1, email.Address)
            .WithValue(CommonColumns.Email.InterfaceConsts.Type, ToAndroidEmailType(email.Type))
            .WithValue(CommonColumns.Email.InterfaceConsts.Label, email.Label)
            .Build()!);
    }

    static void AddAddressInsertDirect(List<ContentProviderOperation> ops, ContactAddress address, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.StructuredPostal.ContentItemType)
            .WithValue(CommonColumns.StructuredPostal.Street, address.Street)
            .WithValue(CommonColumns.StructuredPostal.City, address.City)
            .WithValue(CommonColumns.StructuredPostal.Region, address.State)
            .WithValue(CommonColumns.StructuredPostal.Postcode, address.PostalCode)
            .WithValue(CommonColumns.StructuredPostal.Country, address.Country)
            .WithValue(CommonColumns.StructuredPostal.InterfaceConsts.Type, ToAndroidAddressType(address.Type))
            .WithValue(CommonColumns.StructuredPostal.InterfaceConsts.Label, address.Label)
            .Build()!);
    }

    static void AddOrganizationInsertDirect(List<ContentProviderOperation> ops, ContactOrganization org, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Organization.ContentItemType)
            .WithValue(CommonColumns.Organization.Company, org.Company)
            .WithValue(CommonColumns.Organization.Title, org.Title)
            .WithValue(CommonColumns.Organization.Department, org.Department)
            .Build()!);
    }

    static void AddNoteInsertDirect(List<ContentProviderOperation> ops, string note, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Note.ContentItemType)
            .WithValue(CommonColumns.Note.InterfaceConsts.Data1, note)
            .Build()!);
    }

    static void AddDateInsertDirect(List<ContentProviderOperation> ops, ContactDate date, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Event.ContentItemType)
            .WithValue(CommonColumns.Event.StartDate, ContactDates.Format(date.Date))
            .WithValue(CommonColumns.Event.InterfaceConsts.Type, ToAndroidEventType(date.Type))
            .WithValue(CommonColumns.Event.InterfaceConsts.Label, date.Label)
            .Build()!);
    }

    static void AddRelationshipInsertDirect(List<ContentProviderOperation> ops, ContactRelationship rel, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Relation.ContentItemType)
            .WithValue(CommonColumns.Relation.InterfaceConsts.Data1, rel.Name)
            .WithValue(CommonColumns.Relation.InterfaceConsts.Type, ToAndroidRelationType(rel.Type))
            .WithValue(CommonColumns.Relation.InterfaceConsts.Label, rel.Label)
            .Build()!);
    }

    static void AddWebsiteInsertDirect(List<ContentProviderOperation> ops, ContactWebsite website, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Website.ContentItemType)
            .WithValue(CommonColumns.Website.InterfaceConsts.Data1, website.Url)
            .WithValue(CommonColumns.Website.InterfaceConsts.Label, website.Label)
            .Build()!);
    }

    static void AddPhotoInsertDirect(List<ContentProviderOperation> ops, byte[] photo, long rawContactId)
    {
        ops.Add(ContentProviderOperation
            .NewInsert(DataColumns.ContentUri)!
            .WithValue(DataColumns.InterfaceConsts.RawContactId, rawContactId)
            .WithValue(DataColumns.InterfaceConsts.Mimetype, CommonColumns.Photo.ContentItemType)
            .WithValue(CommonColumns.Photo.InterfaceConsts.Data15, photo)
            .Build()!);
    }

    // ── Utility ──────────────────────────────────────────────────────

    static List<long> GetRawContactIds(string contactId)
    {
        var ids = new List<long>();
        using var cursor = Resolver.Query(
            RawContactsColumns.ContentUri!,
            new[] { RawContactsColumns.InterfaceConsts.Id },
            RawContactsColumns.InterfaceConsts.ContactId + " = ? AND " + RawContactsColumns.InterfaceConsts.Deleted + " = 0",
            new[] { contactId },
            RawContactsColumns.InterfaceConsts.Id + " ASC"
        );

        if (cursor != null)
        {
            while (cursor.MoveToNext())
                ids.Add(cursor.GetLong(0));
        }
        return ids;
    }

    /// <summary>
    /// The display name to store on the structured name row. When any name part is set it is left out, so the provider
    /// builds it from the parts - otherwise a stale display name read earlier would win over a changed given/family name.
    /// </summary>
    static string? StructuredDisplayName(Contact contact)
    {
        var hasParts =
            !string.IsNullOrWhiteSpace(contact.GivenName) ||
            !string.IsNullOrWhiteSpace(contact.FamilyName) ||
            !string.IsNullOrWhiteSpace(contact.MiddleName) ||
            !string.IsNullOrWhiteSpace(contact.NamePrefix) ||
            !string.IsNullOrWhiteSpace(contact.NameSuffix);

        return hasParts ? null : contact.DisplayName;
    }

    // ── Enum mapping: Phone ──────────────────────────────────────────

    static int ToAndroidPhoneType(PhoneType type) => type switch
    {
        PhoneType.Home => (int)Android.Provider.PhoneDataKind.Home,
        PhoneType.Mobile => (int)Android.Provider.PhoneDataKind.Mobile,
        PhoneType.Work => (int)Android.Provider.PhoneDataKind.Work,
        PhoneType.FaxWork => (int)Android.Provider.PhoneDataKind.FaxWork,
        PhoneType.FaxHome => (int)Android.Provider.PhoneDataKind.FaxHome,
        PhoneType.Pager => (int)Android.Provider.PhoneDataKind.Pager,
        PhoneType.Custom => (int)Android.Provider.PhoneDataKind.Custom,
        _ => (int)Android.Provider.PhoneDataKind.Other
    };

    static PhoneType FromAndroidPhoneType(int type) => type switch
    {
        (int)Android.Provider.PhoneDataKind.Home => PhoneType.Home,
        (int)Android.Provider.PhoneDataKind.Mobile => PhoneType.Mobile,
        (int)Android.Provider.PhoneDataKind.Work => PhoneType.Work,
        (int)Android.Provider.PhoneDataKind.FaxWork => PhoneType.FaxWork,
        (int)Android.Provider.PhoneDataKind.FaxHome => PhoneType.FaxHome,
        (int)Android.Provider.PhoneDataKind.Pager => PhoneType.Pager,
        (int)Android.Provider.PhoneDataKind.Custom => PhoneType.Custom,
        _ => PhoneType.Other
    };

    // ── Enum mapping: Email ──────────────────────────────────────────

    static int ToAndroidEmailType(EmailType type) => type switch
    {
        EmailType.Home => (int)Android.Provider.EmailDataKind.Home,
        EmailType.Work => (int)Android.Provider.EmailDataKind.Work,
        EmailType.Custom => (int)Android.Provider.EmailDataKind.Custom,
        _ => (int)Android.Provider.EmailDataKind.Other
    };

    static EmailType FromAndroidEmailType(int type) => type switch
    {
        (int)Android.Provider.EmailDataKind.Home => EmailType.Home,
        (int)Android.Provider.EmailDataKind.Work => EmailType.Work,
        (int)Android.Provider.EmailDataKind.Custom => EmailType.Custom,
        _ => EmailType.Other
    };

    // ── Enum mapping: Address ────────────────────────────────────────

    static int ToAndroidAddressType(AddressType type) => type switch
    {
        AddressType.Home => (int)Android.Provider.AddressDataKind.Home,
        AddressType.Work => (int)Android.Provider.AddressDataKind.Work,
        AddressType.Custom => (int)Android.Provider.AddressDataKind.Custom,
        _ => (int)Android.Provider.AddressDataKind.Other
    };

    static AddressType FromAndroidAddressType(int type) => type switch
    {
        (int)Android.Provider.AddressDataKind.Home => AddressType.Home,
        (int)Android.Provider.AddressDataKind.Work => AddressType.Work,
        (int)Android.Provider.AddressDataKind.Custom => AddressType.Custom,
        _ => AddressType.Other
    };

    // ── Enum mapping: Event/Date ─────────────────────────────────────

    static int ToAndroidEventType(ContactDateType type) => type switch
    {
        ContactDateType.Birthday => (int)Android.Provider.EventDataKind.Birthday,
        ContactDateType.Anniversary => (int)Android.Provider.EventDataKind.Anniversary,
        ContactDateType.Custom => (int)Android.Provider.EventDataKind.Custom,
        _ => (int)Android.Provider.EventDataKind.Other
    };

    static ContactDateType FromAndroidEventType(int type) => type switch
    {
        (int)Android.Provider.EventDataKind.Birthday => ContactDateType.Birthday,
        (int)Android.Provider.EventDataKind.Anniversary => ContactDateType.Anniversary,
        (int)Android.Provider.EventDataKind.Custom => ContactDateType.Custom,
        _ => ContactDateType.Other
    };

    // ── Enum mapping: Relationship ───────────────────────────────────

    static int ToAndroidRelationType(RelationshipType type) => type switch
    {
        RelationshipType.Father => (int)Android.Provider.RelationDataKind.Father,
        RelationshipType.Mother => (int)Android.Provider.RelationDataKind.Mother,
        RelationshipType.Parent => (int)Android.Provider.RelationDataKind.Parent,
        RelationshipType.Brother => (int)Android.Provider.RelationDataKind.Brother,
        RelationshipType.Sister => (int)Android.Provider.RelationDataKind.Sister,
        RelationshipType.Child => (int)Android.Provider.RelationDataKind.Child,
        RelationshipType.Friend => (int)Android.Provider.RelationDataKind.Friend,
        RelationshipType.Spouse => (int)Android.Provider.RelationDataKind.Spouse,
        RelationshipType.Partner => (int)Android.Provider.RelationDataKind.Partner,
        RelationshipType.Assistant => (int)Android.Provider.RelationDataKind.Assistant,
        RelationshipType.Manager => (int)Android.Provider.RelationDataKind.Manager,
        RelationshipType.Custom => (int)Android.Provider.RelationDataKind.Custom,
        _ => (int)Android.Provider.RelationDataKind.Custom
    };

    static RelationshipType FromAndroidRelationType(int type) => type switch
    {
        (int)Android.Provider.RelationDataKind.Father => RelationshipType.Father,
        (int)Android.Provider.RelationDataKind.Mother => RelationshipType.Mother,
        (int)Android.Provider.RelationDataKind.Parent => RelationshipType.Parent,
        (int)Android.Provider.RelationDataKind.Brother => RelationshipType.Brother,
        (int)Android.Provider.RelationDataKind.Sister => RelationshipType.Sister,
        (int)Android.Provider.RelationDataKind.Child => RelationshipType.Child,
        (int)Android.Provider.RelationDataKind.Friend => RelationshipType.Friend,
        (int)Android.Provider.RelationDataKind.Spouse => RelationshipType.Spouse,
        (int)Android.Provider.RelationDataKind.Partner => RelationshipType.Partner,
        (int)Android.Provider.RelationDataKind.Assistant => RelationshipType.Assistant,
        (int)Android.Provider.RelationDataKind.Manager => RelationshipType.Manager,
        (int)Android.Provider.RelationDataKind.Custom => RelationshipType.Custom,
        _ => RelationshipType.Other
    };
}
