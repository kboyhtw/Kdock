using System;
using System.Text;

namespace DecimalCorp.Licensing
{
    /// <summary>Why a product may or may not run. The product turns the code into its own words.</summary>
    public enum LicenceCode
    {
        /// <summary>A licence that passed every check.</summary>
        Licensed,
        /// <summary>No licence, the trial runs.</summary>
        Trial,
        /// <summary>No licence and the trial is over.</summary>
        TrialEnded,
        /// <summary>No licence and the product has no trial.</summary>
        NotRegistered,
        /// <summary>The text is not a licence.</summary>
        NotALicence,
        /// <summary>The signature is wrong (the licence was changed) or its key is not trusted.</summary>
        BadSignature,
        /// <summary>A licence for another product.</summary>
        WrongProduct,
        /// <summary>A licence for another PC.</summary>
        OtherComputer,
        /// <summary>The PC clock is earlier than a time the product has already seen.</summary>
        ClockBack,
        /// <summary>The licence end date is past.</summary>
        Expired,
        /// <summary>An online licence that was not renewed in time.</summary>
        RenewOverdue,
        /// <summary>An older copy of a licence this PC already has a newer one of.</summary>
        Older
    }

    /// <summary>The checks of SPEC.md section 5, in order.</summary>
    public static class LicenceVerifier
    {
        /// <summary>How far the PC clock may be behind the latest time seen before it counts as set back (time zone or sync jumps).</summary>
        public static readonly TimeSpan ClockSlack = TimeSpan.FromHours(2);

        public static LicenceCode Check(LicenceText licence, string product, Fingerprint pc, TrustedKeys keys, DateTime utcNow, LicenceMemory memory)
        {
            var p = licence.Payload;
            if (!keys.Knows(p.Kid) || !keys.Verify(p.Kid, Encoding.ASCII.GetBytes(licence.Signed), licence.Signature)) return LicenceCode.BadSignature;
            if (!string.Equals(p.Product, product, StringComparison.Ordinal)) return LicenceCode.WrongProduct;
            if (!Fingerprint.Matches(p.Fp, pc)) return LicenceCode.OtherComputer;
            if (IsClockBack(utcNow, memory) || utcNow < p.Issued.AddDays(-1)) return LicenceCode.ClockBack;
            if (p.Expires != null && utcNow >= p.Expires) return LicenceCode.Expired;
            if (p.RenewDays > 0 && utcNow >= p.Issued.AddDays(p.RenewDays)) return LicenceCode.RenewOverdue;
            if (memory.NewestIssued.TryGetValue(p.Lid, out var newest) && p.Issued < newest) return LicenceCode.Older;
            return LicenceCode.Licensed;
        }

        /// <summary>
        /// The check another PC can make (a Hub serving updates to its Stations, UPDATES.md section 5): signature, product, expiry and renewal deadline.
        /// It cannot check the fingerprint or the clock of the PC the licence belongs to.
        /// </summary>
        public static LicenceCode CheckElsewhere(LicenceText licence, string product, TrustedKeys keys, DateTime utcNow)
        {
            var p = licence.Payload;
            if (!keys.Knows(p.Kid) || !keys.Verify(p.Kid, Encoding.ASCII.GetBytes(licence.Signed), licence.Signature)) return LicenceCode.BadSignature;
            if (!string.Equals(p.Product, product, StringComparison.Ordinal)) return LicenceCode.WrongProduct;
            if (p.Expires != null && utcNow >= p.Expires) return LicenceCode.Expired;
            if (p.RenewDays > 0 && utcNow >= p.Issued.AddDays(p.RenewDays)) return LicenceCode.RenewOverdue;
            return LicenceCode.Licensed;
        }

        public static bool IsClockBack(DateTime utcNow, LicenceMemory memory) => memory.LastSeen != default && utcNow < memory.LastSeen - ClockSlack;
    }
}
