namespace Pegasus.Core.Cases;

public static class CaseDataFieldNames
{
    public const string PrincipalCode = "principal_code";
    public const string ClaimantName = "claimant_name";
    public const string ClaimantContactNumber = "claimant_contact_number";
    public const string ClaimantAddress = "claimant_address";
    public const string ClaimNumber = "claim_number";
    public const string VehicleRegistration = "vehicle_registration";
    public const string VehicleDescription = "vehicle_description";
    public const string VehicleMake = "vehicle_make";
    public const string VehicleModel = "vehicle_model";
    public const string VehicleYear = "vehicle_year";
    public const string VehicleMileage = "vehicle_mileage";
    public const string VehicleMileageUnit = "vehicle_mileage_unit";
    public const string AccidentCircumstances = "accident_circumstances";
    public const string IncidentDate = "incident_date";
    public const string VatStatus = "vat_status";
    public const string InspectionDate = "inspection_date";
    public const string InspectionDeadline = "inspection_deadline";
    public const string InspectionAddress = "inspection_address";
    public const string InspectionMode = "inspection_mode";
    public const string StorageLocation = "storage_location";

    // The v1 Case workspace facts. They are ordinary case-data
    // rows, so the record gains names here rather than columns anywhere.
    public const string RepairerAddress = "repairer_address";

    // The Case's repairer: the extracted or staff-entered name
    // beside the address already above, and the identity and version of the
    // Contacts directory organisation a member of staff linked. The copied
    // name and address are what the Case keeps, so a later directory edit
    // never rewrites this Case's history.
    public const string RepairerName = "repairer_name";
    public const string RepairerId = "repairer_id";
    public const string RepairerVersion = "repairer_version";
    public const string ClaimSourceId = "claim_source_id";
    public const string ClaimSourceVersion = "claim_source_version";
    public const string ClaimSourceName = "claim_source_name";
    public const string ClaimSourceContactName = "claim_source_contact_name";
    public const string ClaimSourceContactTelephone = "claim_source_contact_telephone";
    public const string ClaimSourceContactEmailAddress = "claim_source_contact_email";
    public const string VehicleMileageDisplayUnit = "vehicle_mileage_display_unit";
    public const string InspectionAddressTreatment = "inspection_address_treatment";
    public const string InspectionLocationChoice = "inspection_location_choice";
    public const string InspectionLocationSourceKind = "inspection_location_source_kind";
    public const string InspectionLocationSourceId = "inspection_location_source_id";
    public const string InspectionLocationSourceVersion = "inspection_location_source_version";
    public const string InspectionLocationSourceLabel = "inspection_location_source_label";
    public const string InspectionVehiclePresent = "inspection_vehicle_present";
    public const string InspectionCondition = "inspection_condition";
    public const string InspectionNotes = "inspection_notes";

    // The Case's own notes beside the Principal and Claim source records' "Notes on
    // every Case" (Contacts planning, 13 September): free text saved with the Case,
    // while the record notes are read live from the record and never copied.
    public const string PrincipalNotes = "principal_notes";
    public const string ClaimSourceNotes = "claim_source_notes";

    // Whether the claimant's vehicle is in hire: staff set it on the Case (yes
    // or no), and a Case where it is absent has not been told.
    public const string InHire = "in_hire";

    // The third party's insurer, filled by intake from the instruction with a
    // recognised name (ThirdPartyInsurers); staff neither type nor change it.
    public const string ThirdPartyInsurer = "third_party_insurer";
}
