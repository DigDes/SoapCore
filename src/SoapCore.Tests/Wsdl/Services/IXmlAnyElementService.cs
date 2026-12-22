using System.ServiceModel;
using System.Xml;
using System.Xml.Serialization;

namespace SoapCore.Tests.Wsdl.Services
{
#pragma warning disable SA1649 // File name should match first type name
#pragma warning disable SA1402 // File may only contain a single type
	[ServiceContract]
	public interface IXmlAnyElementService
	{
		[OperationContract]
		AnyElementArray EchoArray(AnyElementArray value);

		[OperationContract]
		AnyElementSingle EchoSingle(AnyElementSingle value);

		[OperationContract]
		AnyNodeArray EchoNodes(AnyNodeArray value);

		[OperationContract]
		AnyElementNamespace EchoNamespace(AnyElementNamespace value);

		[OperationContract]
		AnyElementEmptyNamespace EchoEmptyNamespace(AnyElementEmptyNamespace value);

		[OperationContract]
		AnyElementChoice EchoChoice(AnyElementChoice value);

		[OperationContract]
		AnyElementSingleChoice EchoSingleChoice(AnyElementSingleChoice value);

		[OperationContract]
		AnyElementArraySingleChoice EchoArraySingleChoice(AnyElementArraySingleChoice value);

		[OperationContract]
		AnyNodeSingle EchoNode(AnyNodeSingle value);

		[OperationContract]
		AnyElementMultipleNamespaces EchoMultipleNamespaces(AnyElementMultipleNamespaces value);

		[OperationContract]
		AnyElementIgnored EchoIgnored(AnyElementIgnored value);
	}

	public class AnyElementArray
	{
		[XmlAnyElement]
#pragma warning disable SA1401 // Exercise XmlSerializer support for public fields.
		public XmlElement[] Any;
#pragma warning restore SA1401 // Exercise XmlSerializer support for public fields.
	}

	public class AnyElementSingle
	{
		[XmlAnyElement]
		public XmlElement Any { get; set; }
	}

	public class AnyNodeArray
	{
		[XmlAnyElement]
		public XmlNode[] Any { get; set; }
	}

	public class AnyElementNamespace
	{
		[XmlAnyElement(Namespace = "urn:extensions")]
		public XmlElement[] Any { get; set; }
	}

	public class AnyElementEmptyNamespace
	{
		[XmlAnyElement(Namespace = "")]
		public XmlElement[] Any { get; set; }
	}

	public class AnyElementChoice
	{
		[XmlElement("Text", typeof(string))]
		[XmlElement("Number", typeof(int))]
		[XmlAnyElement(Namespace = "urn:extensions")]
		public object[] Items { get; set; }
	}

	public class AnyElementSingleChoice
	{
		[XmlElement("Text", typeof(string))]
		[XmlAnyElement(Namespace = "urn:extensions")]
		public object Item { get; set; }
	}

	public class AnyElementArraySingleChoice
	{
		[XmlElement("Text", typeof(string))]
		[XmlAnyElement(Namespace = "urn:extensions")]
		public object[] Items { get; set; }
	}

	public class AnyNodeSingle
	{
		[XmlAnyElement]
		public XmlNode Any { get; set; }
	}

	public class AnyElementMultipleNamespaces
	{
		[XmlAnyElement(Namespace = "urn:first")]
		[XmlAnyElement(Namespace = "urn:second")]
		public XmlElement[] Any { get; set; }
	}

	public class AnyElementIgnored
	{
		public string Value { get; set; }

		[XmlIgnore]
		[XmlAnyElement]
		public XmlElement[] Any { get; set; }
	}
#pragma warning restore SA1649 // File name should match first type name
#pragma warning restore SA1402 // File may only contain a single type
}
