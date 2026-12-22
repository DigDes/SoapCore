using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.ServiceModel;
using System.ServiceModel.Channels;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Schema;
using System.Xml.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using SoapCore.ServiceModel;

namespace SoapCore.Meta
{
	public class MetaBodyWriter : BodyWriter
	{
		private const string FaultSuffix = "Fault";

		//private static int _namespaceCounter = 1;
		private readonly ServiceDescription _service;
		private readonly string _baseUrl;
		private readonly ConcurrentXmlNamespaceLookup _xmlNamespaceLookup;

		private readonly Queue<Type> _enumToBuild;
		private readonly Queue<TypeToBuild> _complexTypeToBuild;

		private readonly HashSet<string> _builtEnumTypes;
		private readonly HashSet<string> _builtComplexTypes;
		private readonly Dictionary<string, Dictionary<string, string>> _requestedDynamicTypes;

		private readonly bool _buildMicrosoftGuid = false;
		private readonly bool _xmlIgnoreOnlyForWsdl = false;
		private IWsdlOperationNameGenerator _wsdlOperationNameGenerator;
		private readonly string _portTypeSuffix;

		public MetaBodyWriter(ServiceDescription service, string baseUrl, ConcurrentXmlNamespaceLookup xmlNamespaceLookup, string bindingName, SoapBindingInfo[] soapBindings, bool buildMicrosoftGuid, IWsdlOperationNameGenerator wsdlOperationNameGenerator, bool xmlIgnoreOnlyForWsdl = false, string portTypeSuffix = "") : base(isBuffered: true)
		{
			_service = service;
			_baseUrl = baseUrl;
			_xmlNamespaceLookup = xmlNamespaceLookup;

			_enumToBuild = new Queue<Type>();
			_complexTypeToBuild = new Queue<TypeToBuild>();
			_builtEnumTypes = new HashSet<string>();
			_builtComplexTypes = new HashSet<string>();
			_requestedDynamicTypes = new Dictionary<string, Dictionary<string, string>>();

			BindingName = bindingName;
			PortName = bindingName;
			SoapBindings = soapBindings;
			_buildMicrosoftGuid = buildMicrosoftGuid;
			_xmlIgnoreOnlyForWsdl = xmlIgnoreOnlyForWsdl;
			_wsdlOperationNameGenerator = wsdlOperationNameGenerator;
			_portTypeSuffix = portTypeSuffix ?? "";
		}

		private SoapBindingInfo[] SoapBindings { get; }
		private string BindingName { get; }
		private string BindingType => _service.GeneralContract.Name + _portTypeSuffix;
		private string PortName { get; }

		private string TargetNameSpace => _service.GeneralContract.Namespace;

		protected override void OnWriteBodyContents(XmlDictionaryWriter writer)
		{
			AddTypes(writer);

			AddMessage(writer);

			AddPortType(writer);

			AddBinding(writer);

			AddService(writer);
		}

		private static string GetOuterInputElementName(OperationDescription operation)
		{
			var inParameters = operation.InParameters;
			if (operation.IsMessageContractRequest
				&& !IsWrappedMessageContractType(inParameters[0].Parameter.ParameterType))
			{
				var messageBodyMember = inParameters[0].Parameter.ParameterType
					.GetPropertyOrFieldMembers().FirstOrDefault(x =>
						x.GetCustomAttributes(typeof(MessageBodyMemberAttribute), false).Any());

				if (messageBodyMember != null)
				{
					return messageBodyMember.Name;
				}
			}

			return operation.Name;
		}

		private static bool IsWrappedMessageContractType(Type type)
		{
			var messageContractAttribute = type.GetCustomAttribute<MessageContractAttribute>();

			if (messageContractAttribute != null)
			{
				return messageContractAttribute.IsWrapped;
			}

			return false;
		}

		private static Type GetMessageContractBodyType(Type type)
		{
			if (!TryGetMessageContractBodyType(type, out var bodyType))
			{
				throw new InvalidOperationException(
					$"Could not get {nameof(PropertyInfo)} or {nameof(FieldInfo)} of custom {nameof(MessageBodyMemberAttribute)} from custom {nameof(MessageContractAttribute)} of type: {type}");
			}

			return bodyType;
		}

		private static string GetMessageContractBodyName(Type type)
		{
			if (!TryGetMessageContractBodyMemberInfo(type, out var memberInfo))
			{
				throw new InvalidOperationException(
					$"Could not get {nameof(MemberInfo)} of custom {nameof(MessageBodyMemberAttribute)} from custom {nameof(MessageContractAttribute)} of type: {type}");
			}

			return memberInfo.Name;
		}

		private static bool TryGetMessageContractBodyType(Type type, out Type bodyType)
		{
			var messageContractAttribute = type.GetCustomAttribute<MessageContractAttribute>();

			if (messageContractAttribute != null && !messageContractAttribute.IsWrapped)
			{
				var messageBodyMembers =
					type
						.GetPropertyOrFieldMembers()
						.Select(mi => new
						{
							Member = mi,
							MessageBodyMemberAttribute = mi.GetCustomAttribute<MessageBodyMemberAttribute>()
						})
						.Where(x => x.MessageBodyMemberAttribute != null)
						.OrderBy(x => x.MessageBodyMemberAttribute.Order)
						.ToList();

				if (messageBodyMembers.Count > 0)
				{
					bodyType = messageBodyMembers[0].Member.GetPropertyOrFieldType();
					return true;
				}
				else
				{
					bodyType = null;
					return false;
				}
			}

			bodyType = type;
			return true;
		}

		private static bool TryGetMessageContractBodyMemberInfo(Type type, out MemberInfo bodyType)
		{
			var messageContractAttribute = type.GetCustomAttribute<MessageContractAttribute>();

			if (messageContractAttribute != null && !messageContractAttribute.IsWrapped)
			{
				var messageBodyMembers =
					type
						.GetPropertyOrFieldMembers()
						.Select(mi => new
						{
							Member = mi,
							MessageBodyMemberAttribute = mi.GetCustomAttribute<MessageBodyMemberAttribute>()
						})
						.Where(x => x.MessageBodyMemberAttribute != null)
						.OrderBy(x => x.MessageBodyMemberAttribute.Order)
						.ToList();

				if (messageBodyMembers.Count > 0)
				{
					bodyType = messageBodyMembers[0].Member;
					return true;
				}
				else
				{
					bodyType = null;
					return false;
				}
			}

			bodyType = type;
			return true;
		}

		private (string soapPrefix, string ns, string qualifiedBindingName, string qualifiedPortName) GetSoapMetaParameters(SoapBindingInfo bindingInfo)
		{
			int soapVersion = 11;
			if (bindingInfo.MessageVersion.Envelope == EnvelopeVersion.Soap12)
			{
				soapVersion = 12;
			}

			(var soapPrefix, var ns) = soapVersion == 12 ? ("soap12", Namespaces.SOAP12_NS) : ("soap", Namespaces.SOAP11_NS);

			var qualifiedBindingName = !string.IsNullOrWhiteSpace(bindingInfo.BindingName) ? bindingInfo.BindingName : (BindingName + $"_{soapPrefix}");
			var qualifiedPortName = !string.IsNullOrWhiteSpace(bindingInfo.PortName) ? bindingInfo.PortName : (PortName + $"_{soapPrefix}");

			return (soapPrefix, ns, qualifiedBindingName, qualifiedPortName);
		}

		private XmlQualifiedName ResolveType(Type type)
		{
			string typeName = type.IsEnum ? type.GetEnumUnderlyingType().Name : type.Name;

			// Handle Guid specially when UseMicrosoftGuid is enabled
			if (typeName == "Guid" && _buildMicrosoftGuid)
			{
				return new XmlQualifiedName("guid", Namespaces.MICROSOFT_TYPES);
			}

			string resolvedType = ClrTypeResolver.ResolveOrDefault(typeName);

			if (string.IsNullOrEmpty(resolvedType))
			{
				throw new ArgumentException($".NET type {typeName} cannot be resolved into XML schema type");
			}

			return new XmlQualifiedName(resolvedType, Namespaces.XMLNS_XSD);
		}

		private void WriteParameters(XmlDictionaryWriter writer, SoapMethodParameterInfo[] parameterInfos, bool isMessageContract)
		{
			var hasWrittenSchema = false;
			var doWriteInlineType = true;
			foreach (var parameterInfo in parameterInfos)
			{
				if (isMessageContract)
				{
					doWriteInlineType = IsWrappedMessageContractType(parameterInfo.Parameter.ParameterType);
				}

				if (doWriteInlineType)
				{
					if (!hasWrittenSchema)
					{
						writer.WriteStartElement("complexType", Namespaces.XMLNS_XSD);
						writer.WriteStartElement("sequence", Namespaces.XMLNS_XSD);
						hasWrittenSchema = true;
					}

					WriteParameterElement(writer, parameterInfo);
				}
				else
				{
					if (TryGetMessageContractBodyType(parameterInfo.Parameter.ParameterType, out var messageBodyType))
					{
						writer.WriteAttributeString("type", "tns:" + messageBodyType.Name);
						_complexTypeToBuild.Enqueue(new TypeToBuild(messageBodyType));
					}
				}
			}

			if (hasWrittenSchema)
			{
				writer.WriteEndElement(); // sequence
				writer.WriteEndElement(); // complexType
			}
		}

		private void WriteParameterElement(XmlDictionaryWriter writer, SoapMethodParameterInfo parameterInfo)
		{
			var elementAttribute = parameterInfo.Parameter.GetCustomAttribute<XmlElementAttribute>();
			bool isUnqualified = elementAttribute?.Form == XmlSchemaForm.Unqualified;
			var elementName = string.IsNullOrWhiteSpace(elementAttribute?.ElementName) ? null : elementAttribute.ElementName;

			var xmlRootAttr = parameterInfo.Parameter.ParameterType.GetCustomAttributes<XmlRootAttribute>().FirstOrDefault();
			var typeRootName = string.IsNullOrWhiteSpace(xmlRootAttr?.ElementName) ? null : xmlRootAttr.ElementName;

			var parameterName = elementName
								?? parameterInfo.Parameter.GetCustomAttribute<MessageParameterAttribute>()?.Name
								?? typeRootName
								?? parameterInfo.Parameter.Name;

			AddSchemaType(writer, parameterInfo.Parameter.ParameterType, parameterName, @namespace: elementAttribute?.Namespace, isUnqualified: isUnqualified);
		}

		private void AddTypes(XmlDictionaryWriter writer)
		{
			writer.WriteStartElement("wsdl", "types", Namespaces.WSDL_NS);
			writer.WriteStartElement("schema", Namespaces.XMLNS_XSD);
			writer.WriteAttributeString("elementFormDefault", "qualified");
			writer.WriteAttributeString("targetNamespace", TargetNameSpace);

			HashSet<Type> headerTypesWritten = new ();

			foreach (var operation in _service.Operations)
			{
				bool hasWrittenOutParameters = false;

				Type[] additionalTypesForOperation = GetKnownTypesFromMethod(operation.DispatchMethod);
				foreach (Type additionalTypeForOperation in additionalTypesForOperation)
				{
					_complexTypeToBuild.Enqueue(new TypeToBuild(additionalTypeForOperation));
				}

				// input parameters of operation
				writer.WriteStartElement("element", Namespaces.XMLNS_XSD);
				writer.WriteAttributeString("name", GetOuterInputElementName(operation));

				if (!operation.IsMessageContractRequest && operation.InParameters.Length == 0)
				{
					writer.WriteStartElement("complexType", Namespaces.XMLNS_XSD);
					writer.WriteEndElement();
				}
				else
				{
					WriteParameters(writer, operation.InParameters, operation.IsMessageContractRequest);
				}

				writer.WriteEndElement(); // element

				// output parameter / return of operation
				writer.WriteStartElement("element", Namespaces.XMLNS_XSD);
				string responseName = operation.Name + "Response";
				if (operation.IsMessageContractRequest && operation.InParameters.Length > 0)
				{
					if (!IsWrappedMessageContractType(operation.InParameters[0].Parameter.ParameterType))
					{
						responseName = GetMessageContractBodyName(operation.ReturnType);
					}
				}

				writer.WriteAttributeString("name", responseName);

				if (operation.DispatchMethod.ReturnType != typeof(void) && operation.DispatchMethod.ReturnType != typeof(Task))
				{
					var returnType = operation.DispatchMethod.ReturnType;
					if (returnType.IsConstructedGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
					{
						returnType = returnType.GetGenericArguments().First();
					}

					var doWriteInlineType = true;

					if (operation.IsMessageContractResponse)
					{
						doWriteInlineType = IsWrappedMessageContractType(returnType);
					}

					if (doWriteInlineType)
					{
						var elementAttribute = operation.DispatchMethod.ReturnType.GetCustomAttribute<XmlElementAttribute>();
						bool isUnqualified = elementAttribute?.Form == XmlSchemaForm.Unqualified;
						var elementName = string.IsNullOrWhiteSpace(elementAttribute?.ElementName) ? null : elementAttribute.ElementName;

						var xmlRootAttr = returnType.GetTypeInfo().GetCustomAttributes<XmlRootAttribute>().FirstOrDefault();
						var typeRootName = string.IsNullOrWhiteSpace(xmlRootAttr?.ElementName) ? null : xmlRootAttr.ElementName;

						var returnName = elementName
										?? operation.DispatchMethod.ReturnParameter.GetCustomAttribute<MessageParameterAttribute>()?.Name
										?? typeRootName
										?? operation.Name + "Result";

						writer.WriteStartElement("complexType", Namespaces.XMLNS_XSD);
						writer.WriteStartElement("sequence", Namespaces.XMLNS_XSD);

						if (operation.ReturnsChoice)
						{
							AddChoice(writer, operation.ReturnChoices);
						}
						else
						{
							AddSchemaType(writer, returnType, returnName, isUnqualified: isUnqualified);
						}

						//Add all outParameters to the complexType
						foreach (var outParameter in operation.OutParameters)
						{
							WriteParameterElement(writer, outParameter);
						}

						hasWrittenOutParameters = true;

						writer.WriteEndElement();
						writer.WriteEndElement();
					}
					else
					{
						var type = GetMessageContractBodyType(returnType);

						if (returnType.IsConstructedGenericType)
						{
							writer.WriteAttributeString("type", Namespaces.XMLNS_XSD + type.Name);
						}
						else
						{
							writer.WriteAttributeString("type", "tns:" + type.Name);
							_complexTypeToBuild.Enqueue(new TypeToBuild(type));
						}
					}
				}
				else
				{
					if (!operation.IsMessageContractResponse)
					{
						writer.WriteStartElement("complexType", Namespaces.XMLNS_XSD);

						if (operation.OutParameters.Length > 0)
						{
							writer.WriteStartElement("sequence", Namespaces.XMLNS_XSD);
							foreach (var outParameter in operation.OutParameters)
							{
								WriteParameterElement(writer, outParameter);
							}

							hasWrittenOutParameters = true;
							writer.WriteEndElement();
						}

						writer.WriteEndElement();
					}
				}

				if (!hasWrittenOutParameters)
				{
					WriteParameters(writer, operation.OutParameters, operation.IsMessageContractResponse);
				}

				writer.WriteEndElement(); // element

				foreach (var faultType in operation.Faults)
				{
					var faultTypeToBuild = new TypeToBuild(faultType);

					//enqueue the complex type itself
					_complexTypeToBuild.Enqueue(faultTypeToBuild);

					//write element pendant for the fault type
					writer.WriteStartElement("element", Namespaces.XMLNS_XSD);
					writer.WriteAttributeString("name", EnsureFaultNaming(faultTypeToBuild.TypeName));
					writer.WriteAttributeString("nillable", "true");
					writer.WriteAttributeString("type", "tns:" + faultTypeToBuild.TypeName);
					writer.WriteEndElement(); // element
				}

				if (operation.HeaderType != null && !headerTypesWritten.Contains(operation.HeaderType))
				{
					var headerTypeToBuild = new TypeToBuild(operation.HeaderType);

					//enqueue the complex type itself
					_complexTypeToBuild.Enqueue(headerTypeToBuild);

					//write element pendant for the header type
					writer.WriteStartElement("element", Namespaces.XMLNS_XSD);
					writer.WriteAttributeString("name", headerTypeToBuild.TypeName);
					writer.WriteAttributeString("type", "tns:" + headerTypeToBuild.TypeName);
					writer.WriteEndElement(); // element

					headerTypesWritten.Add(operation.HeaderType);
				}
			}

			while (_complexTypeToBuild.Count > 0)
			{
				var toBuild = _complexTypeToBuild.Dequeue();
				AddSchemaComplexType(writer, toBuild);
			}

			while (_enumToBuild.Count > 0)
			{
				Type toBuild = _enumToBuild.Dequeue();
				if (toBuild.IsByRef)
				{
					toBuild = toBuild.GetElementType();
				}

				var typeName = toBuild.GetSerializedTypeName();

				if (!_builtEnumTypes.Contains(toBuild.Name))
				{
					writer.WriteStartElement("simpleType", Namespaces.XMLNS_XSD);
					writer.WriteAttributeString("name", typeName);
					writer.WriteStartElement("restriction", Namespaces.XMLNS_XSD);
					writer.WriteAttributeString("base", $"{_xmlNamespaceLookup.LookupPrefix(Namespaces.XMLNS_XSD)}:string");

					// enum values are ordered by the order in which they are specified in the source code.
					var orderedNames = toBuild.GetFields().Where(fi => fi.IsStatic).OrderBy(fi => fi.MetadataToken).Select(fi => fi.Name);

					var membersWithCustomNames = from n in orderedNames
												 join m in toBuild.GetMembers() on n equals m.Name
												 let ca = m.CustomAttributes.FirstOrDefault(ca => ca.AttributeType == typeof(XmlEnumAttribute))
												 select new
												 {
													 m.Name,
													 CustomName =
													 (ca?
																	.ConstructorArguments?
																	.FirstOrDefault()
																	.Value
																??
																ca?
																	.NamedArguments?
																	.FirstOrDefault(a => a.MemberName == "Name")
																	.TypedValue
																	.Value)?
																.ToString()
												 };
					foreach (var member in membersWithCustomNames)
					{
						writer.WriteStartElement("enumeration", Namespaces.XMLNS_XSD);
						writer.WriteAttributeString("value", member.CustomName ?? member.Name);
						writer.WriteEndElement(); // enumeration
					}

					writer.WriteEndElement(); // restriction
					writer.WriteEndElement(); // simpleType

					_builtEnumTypes.Add(toBuild.Name);
				}
			}

			writer.WriteEndElement(); // schema

			if (_buildMicrosoftGuid)
			{
				writer.WriteStartElement("schema", Namespaces.XMLNS_XSD);
				writer.WriteAttributeString("elementFormDefault", "qualified");
				writer.WriteAttributeString("targetNamespace", Namespaces.MICROSOFT_TYPES);

				writer.WriteStartElement("simpleType", Namespaces.XMLNS_XSD);
				writer.WriteAttributeString("name", "guid");

				writer.WriteStartElement("restriction", Namespaces.XMLNS_XSD);
				writer.WriteAttributeString("base", $"{_xmlNamespaceLookup.LookupPrefix(Namespaces.XMLNS_XSD)}:string");

				writer.WriteStartElement("pattern", Namespaces.XMLNS_XSD);
				writer.WriteAttributeString("value", "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
				writer.WriteEndElement(); // pattern

				writer.WriteEndElement(); // restriction

				writer.WriteEndElement(); // simpleType

				writer.WriteEndElement(); // schema
			}

			writer.WriteEndElement(); // wsdl:types
		}

		private Type[] GetKnownTypesFromMethod(MethodInfo methodInfo)
		{
			List<Type> includeTypes = new ();

			if (methodInfo != null)
			{
				object[] customAttributes = methodInfo.GetCustomAttributes(typeof(XmlIncludeAttribute), true);
				foreach (XmlIncludeAttribute attribute in customAttributes)
				{
					includeTypes.Add(attribute.Type);
				}
			}

			return includeTypes.ToArray();
		}

		private void AddMessage(XmlDictionaryWriter writer)
		{
			foreach (var operation in _service.Operations)
			{
				// input
				var hasRequestBody = false;
				var requestTypeName = GetOuterInputElementName(operation);

				//For document/litteral(WS-I we should point to the element
				if (operation.IsMessageContractRequest && operation.InParameters.Length > 0)
				{
					hasRequestBody = TryGetMessageContractBodyType(operation.InParameters[0].Parameter.ParameterType, out var requestType);
				}

				writer.WriteStartElement("wsdl", "message", Namespaces.WSDL_NS);
				writer.WriteAttributeString("name", _wsdlOperationNameGenerator.GenerateWsdlInputMessageName(operation, _service));

				if ((operation.IsMessageContractRequest && hasRequestBody) || !operation.IsMessageContractRequest)
				{
					writer.WriteStartElement("wsdl", "part", Namespaces.WSDL_NS);
					writer.WriteAttributeString("name", "parameters");
					writer.WriteAttributeString("element", "tns:" + requestTypeName);
					writer.WriteEndElement(); // wsdl:part
				}

				writer.WriteEndElement(); // wsdl:message

				var responseTypeName = operation.Name + "Response";

				if (operation.DispatchMethod.ReturnType != typeof(void))
				{
					var returnType = operation.DispatchMethod.ReturnType;

					if (returnType.IsConstructedGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
					{
						returnType = returnType.GetGenericArguments().First();
					}

					if (operation.IsMessageContractResponse && !IsWrappedMessageContractType(returnType))
					{
						responseTypeName = GetMessageContractBodyName(returnType);
					}
				}

				if (operation.IsMessageContractResponse && operation.OutParameters.Length > 0)
				{
					if (!IsWrappedMessageContractType(operation.OutParameters[0].Parameter.ParameterType))
					{
						responseTypeName = GetMessageContractBodyType(operation.OutParameters[0].Parameter.ParameterType).Name;
					}
				}

				// output
				if (!operation.IsOneWay)
				{
					writer.WriteStartElement("wsdl", "message", Namespaces.WSDL_NS);
					writer.WriteAttributeString("name", _wsdlOperationNameGenerator.GenerateWsdlOutputMessageName(operation, _service));
					writer.WriteStartElement("wsdl", "part", Namespaces.WSDL_NS);
					writer.WriteAttributeString("name", "parameters");
					writer.WriteAttributeString("element", "tns:" + responseTypeName);
					writer.WriteEndElement(); // wsdl:part
					writer.WriteEndElement(); // wsdl:message
				}

				if (operation.HeaderType is not null)
				{
					var name = operation.HeaderType.Name;
					writer.WriteStartElement("wsdl", "message", Namespaces.WSDL_NS);
					writer.WriteAttributeString("name", $"{operation.Name}{name}");
					writer.WriteStartElement("wsdl", "part", Namespaces.WSDL_NS);
					writer.WriteAttributeString("name", name);
					writer.WriteAttributeString("element", "tns:" + name);
					writer.WriteEndElement(); // wsdl:part
					writer.WriteEndElement(); // wsdl:message
				}

				AddMessageFaults(writer, operation);
			}
		}

		private void AddMessageFaults(XmlDictionaryWriter writer, OperationDescription operation)
		{
			foreach (var faultName in operation.Faults.Select(f => f.Name).ToArray())
			{
				writer.WriteStartElement("wsdl", "message", Namespaces.WSDL_NS);
				writer.WriteAttributeString("name", $"{BindingType}_{operation.Name}_{EnsureFaultNaming(faultName)}_FaultMessage");
				writer.WriteStartElement("wsdl", "part", Namespaces.WSDL_NS);
				writer.WriteAttributeString("name", "detail");
				writer.WriteAttributeString("element", $"tns:{EnsureFaultNaming(faultName)}");
				writer.WriteEndElement(); // wsdl:part
				writer.WriteEndElement(); // wsdl:message
			}
		}

		private void AddPortType(XmlDictionaryWriter writer)
		{
			writer.WriteStartElement("wsdl", "portType", Namespaces.WSDL_NS);
			writer.WriteAttributeString("name", BindingType);
			foreach (var operation in _service.Operations)
			{
				writer.WriteStartElement("wsdl", "operation", Namespaces.WSDL_NS);
				writer.WriteAttributeString("name", operation.Name);
				writer.WriteStartElement("wsdl", "input", Namespaces.WSDL_NS);
				writer.WriteAttributeString("message", $"tns:{_wsdlOperationNameGenerator.GenerateWsdlInputMessageName(operation, _service)}");
				writer.WriteEndElement(); // wsdl:input
				if (!operation.IsOneWay)
				{
					writer.WriteStartElement("wsdl", "output", Namespaces.WSDL_NS);
					writer.WriteAttributeString("message", $"tns:{_wsdlOperationNameGenerator.GenerateWsdlOutputMessageName(operation, _service)}");
					writer.WriteEndElement(); // wsdl:output
				}

				AddOperationTypeFaults(writer, operation);

				writer.WriteEndElement(); // wsdl:operation
			}

			writer.WriteEndElement(); // wsdl:portType
		}

		private void AddOperationTypeFaults(XmlDictionaryWriter writer, OperationDescription operation)
		{
			foreach (var faultName in operation.Faults.Select(f => f.Name).ToArray())
			{
				writer.WriteStartElement("wsdl", "fault", Namespaces.WSDL_NS);
				writer.WriteAttributeString("name", $"{EnsureFaultNaming(faultName)}");
				writer.WriteAttributeString("message", $"tns:{BindingType}_{operation.Name}_{EnsureFaultNaming(faultName)}_FaultMessage");
				writer.WriteEndElement(); // wsdl:fault
			}
		}

		private string EnsureFaultNaming(string faultName)
		{
			if (faultName.EndsWith(FaultSuffix))
			{
				return faultName;
			}

			return $"{faultName}{FaultSuffix}";
		}

		private void AddBinding(XmlDictionaryWriter writer)
		{
			foreach (var bindingInfo in SoapBindings)
			{
				(var soap, var soapNamespace, var qualifiedBindingName, _) = GetSoapMetaParameters(bindingInfo);

				writer.WriteStartElement("wsdl", "binding", Namespaces.WSDL_NS);
				writer.WriteAttributeString("name", qualifiedBindingName);
				writer.WriteAttributeString("type", "tns:" + BindingType);

				writer.WriteStartElement(soap, "binding", soapNamespace);
				writer.WriteAttributeString("transport", Namespaces.TRANSPORT_SCHEMA);
				writer.WriteEndElement(); // soap:binding

				foreach (var operation in _service.Operations)
				{
					writer.WriteStartElement("wsdl", "operation", Namespaces.WSDL_NS);
					writer.WriteAttributeString("name", operation.Name);

					writer.WriteStartElement(soap, "operation", soapNamespace);
					writer.WriteAttributeString("soapAction", operation.SoapAction);
					writer.WriteAttributeString("style", "document");
					writer.WriteEndElement(); // soap:operation

					writer.WriteStartElement("wsdl", "input", Namespaces.WSDL_NS);
					writer.WriteStartElement(soap, "body", soapNamespace);
					writer.WriteAttributeString("use", "literal");
					writer.WriteEndElement(); // soap:body

					if (operation.HeaderType != null)
					{
						writer.WriteStartElement(soap, "header", soapNamespace);
						writer.WriteAttributeString("message", $"tns:{operation.Name}{operation.HeaderType.Name}");
						writer.WriteAttributeString("part", operation.HeaderType.Name);
						writer.WriteAttributeString("use", "literal");
						writer.WriteEndElement();
					}

					writer.WriteEndElement(); // wsdl:input

					if (!operation.IsOneWay)
					{
						writer.WriteStartElement("wsdl", "output", Namespaces.WSDL_NS);
						writer.WriteStartElement(soap, "body", soapNamespace);
						writer.WriteAttributeString("use", "literal");
						writer.WriteEndElement(); // soap:body
						writer.WriteEndElement(); // wsdl:output
					}

					AddBindingFaults(writer, operation, soap, soapNamespace);

					writer.WriteEndElement(); // wsdl:operation
				}

				writer.WriteEndElement(); // wsdl:binding
			}
		}

		private void AddBindingFaults(XmlDictionaryWriter writer, OperationDescription operation, string soap, string soapNamespace)
		{
			foreach (var faultName in operation.Faults.Select(f => f.Name))
			{
				writer.WriteStartElement("wsdl", "fault", Namespaces.WSDL_NS);
				writer.WriteAttributeString("name", $"{EnsureFaultNaming(faultName)}");

				writer.WriteStartElement(soap, "fault", soapNamespace);
				writer.WriteAttributeString("use", "literal");
				writer.WriteAttributeString("name", $"{EnsureFaultNaming(faultName)}");
				writer.WriteEndElement(); // soap:fault

				writer.WriteEndElement(); // wsdl:fault
			}
		}

		private void AddService(XmlDictionaryWriter writer)
		{
			writer.WriteStartElement("wsdl", "service", Namespaces.WSDL_NS);
			writer.WriteAttributeString("name", _service.ServiceName);

			foreach (var bindingInfo in SoapBindings)
			{
				(var soap, var soapNamespace, var qualifiedBindingName, var qualifiedPortName) = GetSoapMetaParameters(bindingInfo);

				writer.WriteStartElement("wsdl", "port", Namespaces.WSDL_NS);
				writer.WriteAttributeString("name", qualifiedPortName);
				writer.WriteAttributeString("binding", "tns:" + qualifiedBindingName);

				writer.WriteStartElement(soap, "address", soapNamespace);

				writer.WriteAttributeString("location", _baseUrl);
				writer.WriteEndElement(); // soap:address

				writer.WriteEndElement(); // wsdl:port
			}
		}

		private bool HasBaseType(Type type)
		{
			var isArrayType = type.IsArray || typeof(IEnumerable).IsAssignableFrom(type);

			var baseType = type.GetTypeInfo().BaseType;

			return !isArrayType && !type.IsEnum && !type.IsPrimitive && !type.IsValueType && baseType != null
			       && !baseType.Name.Equals("Object")
			       && type.BaseType?.BaseType?.FullName?.Equals("System.Attribute") != true;
		}

		private void AddSchemaComplexType(XmlDictionaryWriter writer, TypeToBuild toBuild)
		{
			var toBuildType = toBuild.Type;
			var toBuildBodyType = GetMessageContractBodyType(toBuildType);
			var isWrappedBodyType = IsWrappedMessageContractType(toBuildType);
			var toBuildName = toBuild.TypeName;

			if (toBuild.IsAnonumous || !_builtComplexTypes.Contains(toBuildName))
			{
				writer.WriteStartElement("complexType", Namespaces.XMLNS_XSD);

				if (!toBuild.IsAnonumous)
				{
					writer.WriteAttributeString("name", toBuildName);
				}

				var hasBaseType = HasBaseType(toBuildType);
				if (hasBaseType)
				{
					writer.WriteStartElement("complexContent", Namespaces.XMLNS_XSD);

					writer.WriteAttributeString("mixed", "false");

					writer.WriteStartElement("extension", Namespaces.XMLNS_XSD);

					var typeName = toBuildType.BaseType.GetSerializedTypeName();
					writer.WriteAttributeString("base", $"tns:{typeName}");

					_complexTypeToBuild.Enqueue(new TypeToBuild(toBuildType.BaseType));
				}

				if (toBuildType.IsArray)
				{
					writer.WriteStartElement("sequence", Namespaces.XMLNS_XSD);
					AddSchemaType(writer, toBuildType.GetElementType(), toBuild.ChildElementName, true);
					writer.WriteEndElement(); // sequence
				}
				else if (typeof(IEnumerable).IsAssignableFrom(toBuildType))
				{
					writer.WriteStartElement("sequence", Namespaces.XMLNS_XSD);
					AddSchemaType(writer, toBuildType.GetGenericType(), toBuild.ChildElementName, true);
					writer.WriteEndElement(); // sequence
				}
				else
				{
					if (!isWrappedBodyType)
					{
						var propertyOrFieldMembers = toBuildBodyType.GetPropertyOrFieldMembers()
							.Where(mi => !mi.IsIgnored(_xmlIgnoreOnlyForWsdl) && mi.DeclaringType == toBuildType)
							.ToList();

						var elements = propertyOrFieldMembers.Where(t => !t.IsAttribute() && t.GetCustomAttribute<XmlAnyAttributeAttribute>() == null).ToList();
						if (elements.Any())
						{
							writer.WriteStartElement("sequence", Namespaces.XMLNS_XSD);
							foreach (var element in elements)
							{
								AddSchemaTypePropertyOrField(writer, element, toBuild);
							}

							writer.WriteEndElement(); // sequence
						}

						var attributes = propertyOrFieldMembers.Where(t => t.IsAttribute() && t.GetCustomAttribute<XmlAnyAttributeAttribute>() == null);
						foreach (var attribute in attributes)
						{
							AddSchemaTypePropertyOrField(writer, attribute, toBuild);
						}

						var anyAttribute = propertyOrFieldMembers.FirstOrDefault(t => t.GetCustomAttribute<XmlAnyAttributeAttribute>() != null);
						if (anyAttribute != null)
						{
							writer.WriteStartElement("anyAttribute", Namespaces.XMLNS_XSD);
							writer.WriteEndElement();
						}
					}
					else
					{
						// TODO: should this also be changed to GetPropertyOrFieldMembers?
						var properties = toBuildType.GetProperties().Where(prop => !prop.IsIgnored(_xmlIgnoreOnlyForWsdl))
							.ToList();

						var elements = properties.Where(t => !t.IsAttribute()).ToList();
						if (elements.Any())
						{
							writer.WriteStartElement("sequence", Namespaces.XMLNS_XSD);
							foreach (var element in elements)
							{
								AddSchemaTypePropertyOrField(writer, element, toBuild);
							}

							writer.WriteEndElement(); // sequence
						}

						var attributes = properties.Where(t => t.IsAttribute());
						foreach (var attribute in attributes)
						{
							AddSchemaTypePropertyOrField(writer, attribute, toBuild);
						}

						var messageBodyMemberFields = toBuildType.GetFields()
							.Where(field => field.CustomAttributes.Any(attr => attr.AttributeType == typeof(MessageBodyMemberAttribute)))
							.OrderBy(field => field.GetCustomAttribute<MessageBodyMemberAttribute>().Order);

						foreach (var field in messageBodyMemberFields)
						{
							var messageBodyMember = field.GetCustomAttribute<MessageBodyMemberAttribute>();

							var fieldName = messageBodyMember.Name ?? field.Name;

							AddSchemaType(writer, field.FieldType, fieldName);
						}
					}
				}

				if (hasBaseType)
				{
					writer.WriteEndElement(); // xs:extension
					writer.WriteEndElement(); // xs:complexContent
				}

				writer.WriteEndElement(); // complexType

				if (isWrappedBodyType)
				{
					writer.WriteStartElement("element", Namespaces.XMLNS_XSD);
					writer.WriteAttributeString("name", toBuildName);
					writer.WriteAttributeString("nillable", "true");
					writer.WriteAttributeString("type", "tns:" + toBuildName);
					writer.WriteEndElement(); // element
				}

				_builtComplexTypes.Add(toBuildName);
			}
		}

		private void AddSchemaTypePropertyOrField(XmlDictionaryWriter writer, MemberInfo member, TypeToBuild parentTypeToBuild)
		{
			var anyElements = member.GetCustomAttributes<XmlAnyElementAttribute>()
				.Where(attribute => string.IsNullOrEmpty(attribute.Name)).ToArray();
			if (member.IsChoice() || anyElements.Length > 1 || (anyElements.Length == 1 && member.GetCustomAttributes<XmlElementAttribute>().Any()))
			{
				writer.WriteStartElement("choice", Namespaces.XMLNS_XSD);

				if (member.GetPropertyOrFieldType().IsEnumerableType())
				{
					writer.WriteAttributeString("minOccurs", "0");
					writer.WriteAttributeString("maxOccurs", "unbounded");
				}
				else if (anyElements.Length > 0)
				{
					writer.WriteAttributeString("minOccurs", "1");
					writer.WriteAttributeString("maxOccurs", "1");
				}

				var choiceElements = member.GetCustomAttributes<XmlElementAttribute>();
				foreach (var choiceElement in choiceElements)
				{
					if (choiceElement != null)
					{
						bool isUnqualifiedChoice = choiceElement?.Form == XmlSchemaForm.Unqualified;
						AddSchemaType(writer, choiceElement.Type ?? member.GetPropertyOrFieldType(), choiceElement.ElementName ?? member.Name, isUnqualified: isUnqualifiedChoice);
					}
				}

				foreach (var anyElement in anyElements)
				{
					AddSchemaAnyElement(writer, anyElement, false);
				}

				writer.WriteEndElement(); // choice
				return;
			}

			if (anyElements.Length > 0)
			{
				// XmlNode implements IEnumerable, but a single XML node is not a collection of extension elements.
				var memberType = member.GetPropertyOrFieldType();
				var isAnyCollection = !typeof(XmlNode).IsAssignableFrom(memberType) && memberType.IsEnumerableType();

				// Multiple XmlAnyElement attributes are handled by the choice branch above, which returns early.
				AddSchemaAnyElement(writer, anyElements[0], isAnyCollection);
				return;
			}

			var createListWithoutProxyType = false;
			var toBuild = new TypeToBuild(member.GetPropertyOrFieldType());

			var arrayItem = member.GetCustomAttribute<XmlArrayItemAttribute>();
			if (arrayItem != null && !string.IsNullOrWhiteSpace(arrayItem.ElementName))
			{
				toBuild.ChildElementName = arrayItem.ElementName;
			}

			bool isUnqualified = false;
			string elementNameFromAttribute = null;
			var elementItem = member.GetCustomAttribute<XmlElementAttribute>();
			var arrayAttribute = member.GetCustomAttribute<XmlArrayAttribute>();
			if (elementItem != null)
			{
				isUnqualified = elementItem.Form == XmlSchemaForm.Unqualified;
				if (!string.IsNullOrWhiteSpace(elementItem.ElementName))
				{
					elementNameFromAttribute = elementItem.ElementName;
					toBuild.ChildElementName = elementNameFromAttribute;
					createListWithoutProxyType = toBuild.Type.IsEnumerableType() && toBuild.Type.Name != "String" && toBuild.Type.Name != "Byte[]";
				}
			}
			else if (arrayAttribute != null)
			{
				isUnqualified = arrayAttribute.Form == XmlSchemaForm.Unqualified;
				if (!string.IsNullOrWhiteSpace(arrayAttribute.ElementName))
				{
					elementNameFromAttribute = arrayAttribute.ElementName;
				}
			}

			var attributeItem = member.GetCustomAttribute<XmlAttributeAttribute>();
			var messageBodyMemberAttribute = member.GetCustomAttribute<MessageBodyMemberAttribute>();
			if (attributeItem != null)
			{
				var name = attributeItem.AttributeName;
				if (string.IsNullOrWhiteSpace(name))
				{
					name = member.Name;
				}

				bool isOptional = member.HasShouldSerializeMethod(parentTypeToBuild);

				AddSchemaType(writer, toBuild, name, isAttribute: true, isUnqualified: isUnqualified, isOptional: isOptional);
			}
			else if (messageBodyMemberAttribute != null)
			{
				var name = messageBodyMemberAttribute.Name;
				if (string.IsNullOrWhiteSpace(name))
				{
					name = member.Name;
				}

				AddSchemaType(writer, toBuild, name, isArray: createListWithoutProxyType, isListWithoutWrapper: createListWithoutProxyType);
			}
			else
			{
				string defaultValue = null;
				var defaultAttributeValue = member.GetCustomAttribute<DefaultValueAttribute>()?.Value;
				if (defaultAttributeValue != null)
				{
					if (defaultAttributeValue is bool value)
					{
						defaultValue = value ? "true" : "false";
					}
					else
					{
						defaultValue = defaultAttributeValue.ToString();
					}
				}

				var hasSpecifiedBoolean = member.DeclaringType.GetProperties()
					.Any(p => p.Name == $"{member.Name}Specified" && p.PropertyType == typeof(bool) && p.GetCustomAttribute<XmlIgnoreAttribute>() != null);

				bool isOptional = member.HasShouldSerializeMethod(parentTypeToBuild);

				AddSchemaType(writer, toBuild, elementNameFromAttribute ?? member.Name ?? parentTypeToBuild.ChildElementName, isArray: createListWithoutProxyType, isListWithoutWrapper: createListWithoutProxyType, isUnqualified: isUnqualified, defaultValue: defaultValue, hasSpecifiedBoolean: hasSpecifiedBoolean, isOptional: isOptional);
			}
		}

		private void AddSchemaAnyElement(XmlDictionaryWriter writer, XmlAnyElementAttribute attribute, bool isCollection)
		{
			writer.WriteStartElement("any", Namespaces.XMLNS_XSD);
			writer.WriteAttributeString("minOccurs", "0");
			writer.WriteAttributeString("maxOccurs", isCollection ? "unbounded" : "1");
			if (!string.IsNullOrEmpty(attribute.Namespace))
			{
				writer.WriteAttributeString("namespace", attribute.Namespace);
			}

			writer.WriteEndElement();
		}

		private void AddChoice(XmlDictionaryWriter writer, IEnumerable<ReturnChoice> returnChoices)
		{
			writer.WriteStartElement("choice", Namespaces.XMLNS_XSD);
			foreach (var choice in returnChoices)
			{
				AddSchemaType(writer, choice.Type, choice.Name, choice.Type.IsArray, choice.Namespace);
			}

			writer.WriteEndElement();
		}

		private void AddSchemaType(XmlDictionaryWriter writer, Type type, string name, bool isArray = false, string @namespace = null, bool isAttribute = false, bool isUnqualified = false)
		{
			AddSchemaType(writer, new TypeToBuild(type), name, isArray, @namespace, isAttribute, isUnqualified: isUnqualified);
		}

		private void AddSchemaType(XmlDictionaryWriter writer, TypeToBuild toBuild, string name, bool isArray = false, string @namespace = null, bool isAttribute = false, bool isListWithoutWrapper = false, bool isUnqualified = false, string defaultValue = null, bool isOptional = false, bool hasSpecifiedBoolean = false)
		{
			var type = toBuild.Type;

			if (typeof(IActionResult).IsAssignableFrom(type) || typeof(IConvertToActionResult).IsAssignableFrom(type))
			{
				var genericArgs = type.GetGenericArguments();

				if (genericArgs.Length > 0)
				{
					type = genericArgs[0];
				}
				else
				{
					type = typeof(object);
				}

				toBuild = new TypeToBuild(type);
			}

			if (type.IsByRef)
			{
				type = type.GetElementType();
			}

			var typeInfo = type.GetTypeInfo();
			var typeName = type.GetSerializedTypeName();

			if (writer.TryAddSchemaTypeFromXmlSchemaProviderAttribute(type, name, SoapSerializer.XmlSerializer, _xmlNamespaceLookup, isUnqualified))
			{
				return;
			}

			var underlyingType = Nullable.GetUnderlyingType(type);

			//if type is a nullable non-system struct
			if (underlyingType?.IsValueType == true && !underlyingType.IsEnum && underlyingType.Namespace != null && underlyingType.Namespace != "System" && !underlyingType.Namespace.StartsWith("System."))
			{
				AddSchemaType(writer, new TypeToBuild(underlyingType) { ChildElementName = toBuild.TypeName }, name, isArray, @namespace, isAttribute, isUnqualified: isUnqualified);
				return;
			}

			writer.WriteStartElement(isAttribute ? "attribute" : "element", Namespaces.XMLNS_XSD);

			// Check for null, since we may use empty NS
			if (@namespace != null)
			{
				writer.WriteAttributeString("targetNamespace", @namespace);
			}
			else if (typeInfo.IsEnum || underlyingType?.IsEnum == true
				|| (typeInfo.IsValueType && typeInfo.Namespace != null && (typeInfo.Namespace == "System" || typeInfo.Namespace.StartsWith("System.")))
				|| (type.Name == "String")
				|| (type.Name == "Byte[]"))
			{
				XmlQualifiedName xsTypename;
				string ns = null;
				if (type == typeof(Guid) && _buildMicrosoftGuid)
				{
					xsTypename = new XmlQualifiedName("guid", Namespaces.MICROSOFT_TYPES);
				}
				else if (typeof(DateTimeOffset).IsAssignableFrom(type))
				{
					// XmlSerializer serializes a DateTimeOffset simply as a string, such as 2024-02-08T09:55:41.2527621+01:00
					xsTypename = ResolveType(typeof(string));
				}
				else if (typeInfo.IsEnum)
				{
					xsTypename = new XmlQualifiedName(typeName, _xmlNamespaceLookup.LookupNamespace("tns"));
					_enumToBuild.Enqueue(type);
				}
				else if (underlyingType?.IsEnum == true)
				{
					xsTypename = new XmlQualifiedName(underlyingType.GetSerializedTypeName(), _xmlNamespaceLookup.LookupNamespace("tns"));
					writer.WriteAttributeString("nillable", "true");
					_enumToBuild.Enqueue(underlyingType);
				}
				else
				{
					if (underlyingType != null)
					{
						xsTypename = ResolveType(underlyingType);
						writer.WriteAttributeString("nillable", "true");
					}
					else
					{
						xsTypename = ResolveType(type);
					}
				}

				if (isAttribute)
				{
					// skip occurence
				}
				else if (isArray)
				{
					writer.WriteAttributeString("minOccurs", "0");
					writer.WriteAttributeString("maxOccurs", "unbounded");
				}
				else
				{
					writer.WriteAttributeString("minOccurs", type.IsValueType && defaultValue == null && !hasSpecifiedBoolean && !isOptional ? "1" : "0");
					writer.WriteAttributeString("maxOccurs", "1");
					if (defaultValue != null)
					{
						writer.WriteAttributeString("default", defaultValue);
					}
				}

				if (string.IsNullOrEmpty(name))
				{
					name = xsTypename.Name;
				}

				writer.WriteAttributeString("name", name);
				WriteQualification(writer, isUnqualified);
				if (ns != null)
				{
					writer.WriteAttributeString("type", $"{ns}:{xsTypename.Name}");
				}
				else
				{
					writer.WriteAttributeString("type", $"{_xmlNamespaceLookup.LookupPrefix(xsTypename.Namespace)}:{xsTypename.Name}");
				}

				if (isAttribute && typeInfo.IsValueType && !isOptional)
				{
					writer.WriteAttributeString("use", "required");
				}
			}
			else
			{
				var newTypeToBuild = new TypeToBuild(type);

				if (!string.IsNullOrWhiteSpace(toBuild.ChildElementName))
				{
					newTypeToBuild.ChildElementName = toBuild.ChildElementName;
					SetUniqueNameForDynamicType(newTypeToBuild);
				}

				writer.WriteAttributeString("minOccurs", "0");
				if (isArray)
				{
					writer.WriteAttributeString("maxOccurs", "unbounded");
					writer.WriteAttributeString("nillable", "true");
				}
				else
				{
					writer.WriteAttributeString("maxOccurs", "1");
				}

				if (type == typeof(Stream) || typeof(Stream).IsAssignableFrom(type))
				{
					name = "StreamBody";

					writer.WriteAttributeString("name", name);
					WriteQualification(writer, isUnqualified);
					writer.WriteAttributeString("type", $"{_xmlNamespaceLookup.LookupPrefix(Namespaces.XMLNS_XSD)}:base64Binary");
				}
				else if (type.IsArray)
				{
					if (string.IsNullOrEmpty(name))
					{
						name = typeName;
					}

					writer.WriteAttributeString("name", name);
					WriteQualification(writer, isUnqualified);

					if (!isArray)
					{
						writer.WriteAttributeString("nillable", "true");
					}

					writer.WriteAttributeString("type", "tns:" + newTypeToBuild.TypeName);

					_complexTypeToBuild.Enqueue(newTypeToBuild);
				}
				else if (typeof(IEnumerable).IsAssignableFrom(type))
				{
					if (string.IsNullOrEmpty(name))
					{
						name = typeName;
					}

					writer.WriteAttributeString("name", name);
					WriteQualification(writer, isUnqualified);

					if (!isArray)
					{
						writer.WriteAttributeString("nillable", "true");
					}

					if (isListWithoutWrapper)
					{
						newTypeToBuild = new TypeToBuild(newTypeToBuild.Type.GetGenericType());
					}

					if (newTypeToBuild.IsAnonumous)
					{
						AddSchemaComplexType(writer, newTypeToBuild);
					}
					else
					{
						writer.WriteAttributeString("type", "tns:" + newTypeToBuild.TypeName);

						_complexTypeToBuild.Enqueue(newTypeToBuild);
					}
				}
				else if (type == typeof(object))
				{
					if (string.IsNullOrEmpty(name))
					{
						name = typeName;
					}

					writer.WriteAttributeString("name", name);
					WriteQualification(writer, isUnqualified);
				}
				else if (toBuild.IsAnonumous)
				{
					if (string.IsNullOrEmpty(name))
					{
						name = typeName;
					}

					writer.WriteAttributeString("name", name);
					WriteQualification(writer, isUnqualified);
					AddSchemaComplexType(writer, newTypeToBuild);
				}
				else
				{
					if (string.IsNullOrEmpty(name))
					{
						name = typeName;
					}

					writer.WriteAttributeString("name", name);
					WriteQualification(writer, isUnqualified);
					writer.WriteAttributeString("type", "tns:" + newTypeToBuild.TypeName);

					_complexTypeToBuild.Enqueue(newTypeToBuild);
				}
			}

			writer.WriteEndElement(); // element
		}

		private void WriteQualification(XmlDictionaryWriter writer, bool isUnqualified)
		{
			if (isUnqualified)
			{
				writer.WriteAttributeString("form", "unqualified");
			}
		}

		private void SetUniqueNameForDynamicType(TypeToBuild dynamicType)
		{
			if (!_requestedDynamicTypes.TryGetValue(dynamicType.TypeName, out var elementsList))
			{
				var elementsMap = new Dictionary<string, string> { { dynamicType.ChildElementName, string.Empty } };
				_requestedDynamicTypes.Add(dynamicType.TypeName, elementsMap);
				return;
			}

			if (elementsList.TryGetValue(dynamicType.ChildElementName, out var assotiatedPostfix))
			{
				dynamicType.TypeName += $"{assotiatedPostfix}";
			}
			else
			{
				var newPostfix = $"{elementsList.Count}";
				dynamicType.TypeName += $"{newPostfix}";
				elementsList.Add(dynamicType.ChildElementName, newPostfix);
			}
		}
	}
}
