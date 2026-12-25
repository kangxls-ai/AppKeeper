import java.io.*;
import java.nio.ByteBuffer;
import java.nio.file.*;
import java.util.*;

public final class PigeonRelaySelfTest {
    static void check(boolean ok,String message){if(!ok)throw new AssertionError(message);}
    static void rejected(byte[] input)throws Exception{try{PigeonRelay.readFrame(new ByteArrayInputStream(input));throw new AssertionError("Invalid frame accepted");}catch(IOException expected){}}
    public static void main(String[] args)throws Exception{
        var output=new ByteArrayOutputStream();var packet=Map.of("op","hello","name","中文 🐦");PigeonRelay.writeFrame(output,packet);check(PigeonRelay.readFrame(new ByteArrayInputStream(output.toByteArray())).equals(packet),"UTF-8 frame roundtrip");
        rejected(ByteBuffer.allocate(4).putInt(Integer.MAX_VALUE).array());rejected(ByteBuffer.allocate(8).putInt(4).putInt(33).array());
        Path home=Files.createTempDirectory(Path.of(args[0]),"relay-unit-");String from="A".repeat(64),to="B".repeat(64),id=UUID.randomUUID().toString();long now=System.currentTimeMillis();
        try(PigeonRelay relay=new PigeonRelay(home)){
            Properties item=new Properties();item.setProperty("from",from);item.setProperty("to",to);item.setProperty("id",id);item.setProperty("state","queued");item.setProperty("body","opaque-test-envelope");item.setProperty("expires",""+(now+1000));item.setProperty("keepUntil",""+(now+1000+PigeonRelay.WEEK));relay.persist(item);relay.mail.put(from+"-"+id,item);
            relay.collect(now+1001);check(item.getProperty("state").equals("expired")&&!item.containsKey("body"),"7-day expiry removes encrypted body");
            check(!PigeonRelay.read(relay.record(item)).containsKey("body"),"expired body removed durably");
            for(int i=0;i<8;i++)relay.rate("resolve:test",8);try{relay.rate("resolve:test",8);throw new AssertionError("Pair-code request rate not bounded");}catch(IOException expected){}
        }
        try(PigeonRelay relay=new PigeonRelay(home)){check(relay.mail.size()==1,"receipt survives restart");relay.collect(now+PigeonRelay.WEEK+2000);check(relay.mail.isEmpty(),"receipt expires without retaining content");}
        System.out.println("PASS: bounded UTF-8 frames, durable expiry, receipt retention and pairing rate limits");
    }
}
