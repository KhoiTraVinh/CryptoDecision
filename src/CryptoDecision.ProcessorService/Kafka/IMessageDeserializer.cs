namespace CryptoDecision.ProcessorService.Kafka;

/// <summary>Deserializes one Kafka message type; one implementation per schema.</summary>
public interface IMessageDeserializer<TMessage> where TMessage : class
{
    TMessage? Deserialize(string json);
}
