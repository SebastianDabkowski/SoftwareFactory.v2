# inFakt REST API v3

Factory reference for offline contract tests, reviewed 2027-01-01. These are selected documented facts. They do not identify the field rejected in any particular request. Use only a local fake transport with synthetic data.

## Creating a proforma

[Create invoice](https://docs.infakt.pl/api/invoices-create/) and [validation responses](https://docs.infakt.pl/poradniki/fakturowanie/wystaw-fakture/)

- Synchronous POST /invoices.json relative to the configured v3 base. The JSON root contains invoice. Set invoice.kind to proforma. Do not mix the synchronous response with the asynchronous job API.
- For a company check client_company_name, for an individual check client_first_name and client_last_name. Include client_city. client_tax_code is an optional string. client_business_activity_kind supports private_person, self_employed and other_business. When using client_id, check which fields are inherited.
- Each services item requires name and tax_symbol (strings). unit is a string, quantity a number. Documented price fields include unit_net_price, net_price, gross_price and tax_price in integer grosze for PLN. Distinguish item totals from unit amounts. Do not infer a unit gross field or additional mandatory fields from a stub. Compare the actual serialized JSON with the request schema, including a quantity greater than one.
- HTTP 422 indicates validation failure. Extract only allowlisted field names from errors when available. Do not record field values or the response. A documentation error is separate from transaction status.

## PDF and recovery

[Download PDF](https://docs.infakt.pl/api/invoices-download-pdf/) and [environment configuration](https://docs.infakt.pl/poradniki/przenies-na-produkcje/)

- GET /invoices/{id}/pdf.json with required document_type, for example original. The identifier may be numeric or a UUID. HTTP 200 returns a PDF. First download may change draft status to printed.
- check_duplicate_number can reject a repeated invoice number. This is insufficient to assume replay safety. Factory test policy requires separate create, download and delivery outcomes. Preserve the provider reference across retries. Reconcile unknown creation or delivery outcomes before another write. Never issue, print or send a real document during tests.
