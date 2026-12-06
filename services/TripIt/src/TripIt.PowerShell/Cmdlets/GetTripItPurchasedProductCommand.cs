using System.ComponentModel;
using System.Management.Automation;

namespace TripIt.PowerShell;

[Description(TripItDocs.PurchasedProductCommand)]
[Cmdlet(VerbsCommon.Get, "TripItPurchasedProduct")]
[OutputType(typeof(TripIt.Models.PurchasedProductInfo))]
public sealed class GetTripItPurchasedProductCommand : TripItCmdletBase
{
    protected override void ProcessRecord()
    {
        var result = RunSync(Operations.ReadPurchasedProductsAsync);
        WriteObject(result);
    }
}
