using System.Text;
using System.Xml;
using System.Xml.Linq;
using CopyService;
using Grpc.Core;

public static class SoapEndpoint
{
    private const string SoapEnv = "http://schemas.xmlsoap.org/soap/envelope/";
    private const string LibNs = "http://scm4116.example.com/library";

    public static void MapSoapEndpoints(this WebApplication app)
    {
        app.MapGet("/soap/availability", async (HttpContext ctx) =>
        {
            if (!ctx.Request.Query.ContainsKey("wsdl"))
            {
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.WriteAsync("POST a SOAP 1.1 request here. Add ?wsdl to get the contract.");
                return;
            }

            var location = $"{ctx.Request.Scheme}://{ctx.Request.Host}/soap/availability";
            ctx.Response.ContentType = "text/xml; charset=utf-8";
            await ctx.Response.WriteAsync(BuildWsdl(location));
        }).AllowAnonymous();

        app.MapPost("/soap/availability",
            async (HttpContext ctx, LoanStorage storage, CopyGrpc.CopyGrpcClient copy) =>
        {
            XDocument doc;
            try
            {
                var settings = new XmlReaderSettings
                {
                    Async = true,
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null
                };
                using var reader = XmlReader.Create(ctx.Request.Body, settings);
                doc = await XDocument.LoadAsync(reader, LoadOptions.None, ctx.RequestAborted);
            }
            catch (XmlException)
            {
                await WriteAsync(ctx, 500, Fault("soapenv:Client", "Malformed XML request."));
                return;
            }

            var root = doc.Root;
            var request = root?.Name == XName.Get("Envelope", SoapEnv)
                ? root!.Element(XName.Get("Body", SoapEnv))?.Element(XName.Get("GetAvailabilityRequest", LibNs))
                : null;

            if (request == null)
            {
                await WriteAsync(ctx, 500, Fault("soapenv:Client",
                    "Expected a GetAvailabilityRequest inside a SOAP 1.1 envelope."));
                return;
            }

            var resourceId = request.Element(XName.Get("ResourceId", LibNs))?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(resourceId) || !storage.ValidResource(resourceId))
            {
                await WriteAsync(ctx, 500, Fault("soapenv:Client", "Invalid resource ID."));
                return;
            }

            try
            {
                var reply = await copy.GetCopyAsync(new GetCopyRequest { Id = resourceId },
                    deadline: DateTime.UtcNow.AddSeconds(5));

                var response = new XElement(XName.Get("GetAvailabilityResponse", LibNs),
                    new XAttribute(XNamespace.Xmlns + "lib", LibNs),
                    new XElement(XName.Get("ResourceId", LibNs), reply.Id),
                    new XElement(XName.Get("Capacity", LibNs), reply.Capacity),
                    new XElement(XName.Get("Available", LibNs), reply.Available));

                await WriteAsync(ctx, 200, Envelope(response));
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
            {
                await WriteAsync(ctx, 500, Fault("soapenv:Client", "Invalid resource ID."));
            }
            catch (RpcException)
            {
                await WriteAsync(ctx, 500, Fault("soapenv:Server", "Copy service unavailable."));
            }
        }).AllowAnonymous();
    }

    private static XElement Envelope(XElement bodyContent) =>
        new(XName.Get("Envelope", SoapEnv),
            new XAttribute(XNamespace.Xmlns + "soapenv", SoapEnv),
            new XElement(XName.Get("Body", SoapEnv), bodyContent));

    private static XElement Fault(string code, string message) =>
        Envelope(new XElement(XName.Get("Fault", SoapEnv),
            new XElement("faultcode", code),
            new XElement("faultstring", message)));

    private static async Task WriteAsync(HttpContext ctx, int status, XElement envelope)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/xml; charset=utf-8";
        await ctx.Response.WriteAsync(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + envelope.ToString(SaveOptions.DisableFormatting));
    }

    private static string BuildWsdl(string location) => $"""
<?xml version="1.0" encoding="utf-8"?>
<wsdl:definitions name="LibraryAvailability"
    targetNamespace="http://scm4116.example.com/library"
    xmlns:wsdl="http://schemas.xmlsoap.org/wsdl/"
    xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/"
    xmlns:xsd="http://www.w3.org/2001/XMLSchema"
    xmlns:tns="http://scm4116.example.com/library">
  <wsdl:types>
    <xsd:schema targetNamespace="http://scm4116.example.com/library" elementFormDefault="qualified">
      <xsd:element name="GetAvailabilityRequest">
        <xsd:complexType>
          <xsd:sequence>
            <xsd:element name="ResourceId" type="xsd:string"/>
          </xsd:sequence>
        </xsd:complexType>
      </xsd:element>
      <xsd:element name="GetAvailabilityResponse">
        <xsd:complexType>
          <xsd:sequence>
            <xsd:element name="ResourceId" type="xsd:string"/>
            <xsd:element name="Capacity" type="xsd:int"/>
            <xsd:element name="Available" type="xsd:int"/>
          </xsd:sequence>
        </xsd:complexType>
      </xsd:element>
    </xsd:schema>
  </wsdl:types>
  <wsdl:message name="GetAvailabilityIn">
    <wsdl:part name="parameters" element="tns:GetAvailabilityRequest"/>
  </wsdl:message>
  <wsdl:message name="GetAvailabilityOut">
    <wsdl:part name="parameters" element="tns:GetAvailabilityResponse"/>
  </wsdl:message>
  <wsdl:portType name="AvailabilityPort">
    <wsdl:operation name="GetAvailability">
      <wsdl:input message="tns:GetAvailabilityIn"/>
      <wsdl:output message="tns:GetAvailabilityOut"/>
    </wsdl:operation>
  </wsdl:portType>
  <wsdl:binding name="AvailabilityBinding" type="tns:AvailabilityPort">
    <soap:binding style="document" transport="http://schemas.xmlsoap.org/soap/http"/>
    <wsdl:operation name="GetAvailability">
      <soap:operation soapAction="http://scm4116.example.com/library/GetAvailability"/>
      <wsdl:input><soap:body use="literal"/></wsdl:input>
      <wsdl:output><soap:body use="literal"/></wsdl:output>
    </wsdl:operation>
  </wsdl:binding>
  <wsdl:service name="AvailabilityService">
    <wsdl:port name="AvailabilityPort" binding="tns:AvailabilityBinding">
      <soap:address location="{location}"/>
    </wsdl:port>
  </wsdl:service>
</wsdl:definitions>
""";
}
