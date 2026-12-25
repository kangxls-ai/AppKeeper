import javax.net.ssl.*;
import java.io.*;
import java.net.*;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.nio.file.attribute.PosixFilePermissions;
import java.security.*;
import java.security.cert.*;
import java.time.*;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicBoolean;

/** Java 21 only. Opaque TLS tunnels and bounded, durable encrypted mailboxes. */
public final class PigeonRelay implements AutoCloseable {
    static final int FRAME = 128 * 1024;
    static final long WEEK = Duration.ofDays(7).toMillis();
    final Path home, spool;
    final Properties config;
    final SSLContext tls;
    final String pin;
    final byte[] secret;
    final ExecutorService workers = Executors.newVirtualThreadPerTaskExecutor();
    final Semaphore slots = new Semaphore(256);
    final ConcurrentHashMap<String, Device> devices = new ConcurrentHashMap<>();
    final ConcurrentHashMap<String, BlockingQueue<Waiter>> waiting = new ConcurrentHashMap<>();
    final ConcurrentHashMap<String, Invite> invites = new ConcurrentHashMap<>();
    final ConcurrentHashMap<String, Window> rates = new ConcurrentHashMap<>();
    final Map<String, Properties> mail = new HashMap<>();
    long nextSequence;
    final ScheduledExecutorService cleanup = Executors.newSingleThreadScheduledExecutor();
    final SecureRandom random = new SecureRandom();
    SSLServerSocket server;
    volatile boolean closed;
    record Device(String key, String name, String hosts, String port, long seen) {}
    record Invite(String key, long expiry) {}
    static final class Window { long start=System.currentTimeMillis(); int count; }
    static final class Waiter {
        final SSLSocket socket; final CompletableFuture<Boolean> done = new CompletableFuture<>();
        final AtomicBoolean claimed = new AtomicBoolean();
        Waiter(SSLSocket socket) { this.socket=socket; }
    }
    public PigeonRelay(Path directory) throws Exception {
        home=directory.toAbsolutePath().normalize(); Files.createDirectories(home); privatePath(home,true);
        Path file=home.resolve("relay.properties");
        if(!Files.exists(file)) {
            Properties defaults=new Properties(); defaults.setProperty("bind","0.0.0.0"); defaults.setProperty("port","48621");
            defaults.setProperty("secret",Base64.getUrlEncoder().withoutPadding().encodeToString(random.generateSeed(32)));
            defaults.setProperty("storePassword",Base64.getUrlEncoder().withoutPadding().encodeToString(random.generateSeed(32)));
            defaults.setProperty("dataDirectory","data"); defaults.setProperty("logDirectory","logs");
            defaults.setProperty("maxMessages","100000"); defaults.setProperty("maxMessagesPerSender","10000");
            atomic(file,defaults);
        }
        config=read(file); secret=config.getProperty("secret","").getBytes(StandardCharsets.UTF_8);
        if(secret.length<32||secret.length>256||config.getProperty("secret").chars().anyMatch(Character::isISOControl))throw new IllegalArgumentException("secret must contain 32..256 UTF-8 bytes without control characters");
        spool=home.resolve(config.getProperty("dataDirectory","data")).normalize(); Files.createDirectories(spool); privatePath(spool,true);
        Path logs=home.resolve(config.getProperty("logDirectory","logs")).normalize(); Files.createDirectories(logs); privatePath(logs,true);
        Path keys=home.resolve("identity.p12");
        if(!Files.exists(keys)) {
            String tool=Path.of(System.getProperty("java.home"),"bin",System.getProperty("os.name").startsWith("Windows")?"keytool.exe":"keytool").toString();
            ProcessBuilder builder=new ProcessBuilder(tool,"-genkeypair","-alias","relay","-keyalg","RSA","-keysize","3072","-sigalg","SHA256withRSA","-validity","3650","-dname","CN=Pigeon Relay","-storetype","PKCS12","-keystore",keys.toString(),"-storepass:env","PIGEON_STORE_PASSWORD")
                .redirectErrorStream(true).redirectOutput(ProcessBuilder.Redirect.DISCARD);
            Process p=withEnv(builder,"PIGEON_STORE_PASSWORD",config.getProperty("storePassword")).start();
            if(!p.waitFor(45,TimeUnit.SECONDS)||p.exitValue()!=0){p.destroyForcibly();throw new IOException("keytool could not create server identity; use JDK 21 or later");}
            privatePath(keys,false);
        }
        char[] password=config.getProperty("storePassword").toCharArray();
        KeyStore store=KeyStore.getInstance("PKCS12");try(var in=Files.newInputStream(keys)){store.load(in,password);}
        pin=hex(MessageDigest.getInstance("SHA-256").digest(store.getCertificate("relay").getEncoded()));
        KeyManagerFactory km=KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()); km.init(store,password);
        // Devices use self-signed identities. Application access additionally requires the
        // deployment secret, and every peer tunnel independently checks its paired fingerprint.
        X509TrustManager trust=new X509TrustManager(){
            public X509Certificate[] getAcceptedIssuers(){return new X509Certificate[0];}
            public void checkServerTrusted(X509Certificate[] c,String a)throws CertificateException{check(c);}
            public void checkClientTrusted(X509Certificate[] c,String a)throws CertificateException{check(c);}
            void check(X509Certificate[] c)throws CertificateException{
                if(c==null||c.length==0||c.length>4)throw new CertificateException("Missing device identity");
                c[0].checkValidity();try{c[0].verify(c[0].getPublicKey());}catch(Exception e){throw new CertificateException("Device identity must be self-signed",e);}
            }
        };
        tls=SSLContext.getInstance("TLS"); tls.init(km.getKeyManagers(),new TrustManager[]{trust},random);
        try(var paths=Files.list(spool)) { for(Path path:paths.filter(p->p.getFileName().toString().matches("[A-F0-9]{64}-[a-f0-9-]{36}\\.properties")).limit(100001).toList()){
            if(mail.size()>=100000)throw new IOException("Mailbox exceeds startup limit");
            if(Files.size(path)>FRAME*2L)throw new IOException("Oversized mailbox record");
            Properties item=read(path); validateKey(item.getProperty("from")); validateKey(item.getProperty("to")); UUID.fromString(item.getProperty("id"));
            nextSequence=Math.max(nextSequence,Long.parseLong(item.getProperty("seq",item.getProperty("expires"))));
            item.remove("body");mail.put(item.getProperty("from")+"-"+item.getProperty("id"),item);
        }}
        collect(System.currentTimeMillis());
    }
    // Keep secrets out of process arguments and logs.
    static ProcessBuilder withEnv(ProcessBuilder p,String name,String value){p.environment().put(name,value);return p;}
    public void start() throws Exception {
        server=(SSLServerSocket)tls.getServerSocketFactory().createServerSocket(); server.setReuseAddress(true);
        server.setNeedClientAuth(true);server.setEnabledProtocols(new String[]{"TLSv1.3","TLSv1.2"});
        server.bind(new InetSocketAddress(config.getProperty("bind"),Integer.parseInt(config.getProperty("port"))),64);
        cleanup.scheduleAtFixedRate(()->{try{collect(System.currentTimeMillis());}catch(Exception e){log("cleanup failed: "+e.getClass().getSimpleName());}},30,30,TimeUnit.SECONDS);
        workers.submit(()->{while(!closed)try{SSLSocket socket=(SSLSocket)server.accept();if(!slots.tryAcquire()){socket.close();continue;}workers.submit(()->serve(socket));}catch(IOException e){if(!closed)log("accept failed");}});
        log("started port="+server.getLocalPort()+" certificate="+pin);
    }
    public int port(){return server.getLocalPort();}
    void log(String event){
        String line=Instant.now()+" "+event+System.lineSeparator();System.out.print(line);
        try{Path file=home.resolve(config.getProperty("logDirectory","logs")).resolve(LocalDate.now()+".log");Files.writeString(file,line,StandardOpenOption.CREATE,StandardOpenOption.APPEND);privatePath(file,false);
            try(var logs=Files.list(file.getParent())){for(Path old:logs.filter(p->p.getFileName().toString().matches("\\d{4}-\\d{2}-\\d{2}\\.log")&&p.getFileName().toString().compareTo(LocalDate.now().minusDays(14)+".log")<0).toList())Files.deleteIfExists(old);}
        }catch(IOException ignored){}
    }
    void serve(SSLSocket socket){
        try(socket){
            socket.setSoTimeout(10000); socket.startHandshake();
            String identity=hex(MessageDigest.getInstance("SHA-256").digest(socket.getSession().getPeerCertificates()[0].getEncoded()));
            Map<String,String> auth=readFrame(socket.getInputStream());
            if(!"hello".equals(auth.get("op"))||!MessageDigest.isEqual(secret,auth.getOrDefault("secret","").getBytes(StandardCharsets.UTF_8)))throw new IOException("Unauthorized");
            rate(identity,600); writeFrame(socket.getOutputStream(),Map.of("op","ok","key",identity));
            Map<String,String> request=readFrame(socket.getInputStream()); String op=request.getOrDefault("op","");
            switch(op){
                case "presence","wait" -> {
                    if(devices.size()>=2048&&!devices.containsKey(identity))throw new IOException("Device limit");
                    String name=request.getOrDefault("name","Device");if(name.isBlank()||name.length()>100)throw new IOException("Invalid name");
                    String hosts=request.getOrDefault("hosts","");if(hosts.length()>512||!hosts.matches("[0-9.,]*"))throw new IOException("Invalid hosts");
                    int port=Integer.parseInt(request.getOrDefault("port","1"));if(port<1||port>65535)throw new IOException("Invalid port");
                    devices.put(identity,new Device(identity,name,hosts,""+port,System.currentTimeMillis()));
                    if(op.equals("presence"))writeFrame(socket.getOutputStream(),Map.of("op","ok"));else waitForTunnel(identity,socket);
                }
                case "list" -> {for(Device d:devices.values().stream().filter(d->!d.key.equals(identity)&&System.currentTimeMillis()-d.seen<35000).limit(256).toList())writeFrame(socket.getOutputStream(),Map.of("op","device","key",d.key,"name",d.name,"hosts",d.hosts,"port",d.port));writeFrame(socket.getOutputStream(),Map.of("op","end"));}
                case "connect" -> tunnel(identity,request.get("peer"),socket);
                case "invite" -> {rate("invite:"+identity,20);if(invites.size()>4096)throw new IOException("Invite limit");String code;do{code=String.format("%06d",random.nextInt(1000000));}while(invites.putIfAbsent(code,new Invite(identity,System.currentTimeMillis()+300000))!=null);writeFrame(socket.getOutputStream(),Map.of("op","invite","code",code));}
                case "resolve" -> {rate("resolve:"+identity,8);Invite offer=invites.remove(request.get("code"));Device d=offer==null||offer.expiry<System.currentTimeMillis()?null:devices.get(offer.key);if(d==null)writeFrame(socket.getOutputStream(),Map.of("op","missing"));else writeFrame(socket.getOutputStream(),Map.of("op","device","key",d.key,"name",d.name,"hosts",d.hosts,"port",d.port));}
                case "put" -> put(identity,request,socket);
                case "fetch" -> {collect(System.currentTimeMillis());synchronized(mail){for(Properties item:pendingFor(identity))writeFrame(socket.getOutputStream(),Map.of("op","mail","from",item.getProperty("from"),"id",item.getProperty("id"),"body",read(record(item)).getProperty("body")));}writeFrame(socket.getOutputStream(),Map.of("op","end"));}
                case "ack" -> {String from=request.get("from");validateKey(from);String id=uuid(request.get("id"));synchronized(mail){Properties item=mail.get(from+"-"+id);if(item!=null&&identity.equals(item.getProperty("to"))){item.setProperty("state","delivered");item.remove("body");item.setProperty("keepUntil",""+(System.currentTimeMillis()+WEEK));persist(item);}}writeFrame(socket.getOutputStream(),Map.of("op","ok"));}
                case "receipts" -> {collect(System.currentTimeMillis());synchronized(mail){for(Properties item:mail.values().stream().filter(m->identity.equals(m.getProperty("from"))&&!"queued".equals(m.getProperty("state"))).limit(64).toList())writeFrame(socket.getOutputStream(),Map.of("op","receipt","id",item.getProperty("id"),"state",item.getProperty("state")));}writeFrame(socket.getOutputStream(),Map.of("op","end"));}
                case "forget" -> {String id=uuid(request.get("id"));synchronized(mail){Properties item=mail.get(identity+"-"+id);if(item!=null&&!"queued".equals(item.getProperty("state"))){Files.deleteIfExists(record(item));mail.remove(identity+"-"+id);}}writeFrame(socket.getOutputStream(),Map.of("op","ok"));}
                case "discard" -> {String id=uuid(request.get("id"));synchronized(mail){Properties item=mail.remove(identity+"-"+id);if(item!=null)Files.deleteIfExists(record(item));}writeFrame(socket.getOutputStream(),Map.of("op","ok"));}
                default -> throw new IOException("Unsupported operation");
            }
        }catch(Exception e){/* No secrets, contents or credentials in request logs. */}
        finally{slots.release();}
    }
    void waitForTunnel(String id,SSLSocket socket)throws Exception{
        var queue=waiting.computeIfAbsent(id,k->new LinkedBlockingQueue<>(4));Waiter waiter=new Waiter(socket);
        if(!queue.offer(waiter))throw new IOException("Too many listeners");
        try{try{waiter.done.get(25000,TimeUnit.MILLISECONDS);}catch(TimeoutException e){if(waiter.claimed.compareAndSet(false,true))writeFrame(socket.getOutputStream(),Map.of("op","idle"));else waiter.done.get(30,TimeUnit.MINUTES);}}
        finally{queue.remove(waiter);if(queue.isEmpty())waiting.remove(id,queue);}
    }
    void tunnel(String from,String target,SSLSocket source)throws Exception{
        validateKey(target);if(from.equals(target))throw new IOException("Self connection");
        var queue=waiting.get(target);Waiter waiter=null;
        if(queue!=null){Waiter next;while((next=queue.poll())!=null)if(next.claimed.compareAndSet(false,true)){waiter=next;break;}}
        if(waiter==null){writeFrame(source.getOutputStream(),Map.of("op","offline"));return;}
        Waiter selected=waiter;
        try{
            source.setSoTimeout(300000);selected.socket.setSoTimeout(300000);
            writeFrame(selected.socket.getOutputStream(),Map.of("op","ready","peer",from));
            writeFrame(source.getOutputStream(),Map.of("op","ready","peer",target));
            var a=workers.submit(()->pump(source,selected.socket));
            pump(selected.socket,source);a.get(10,TimeUnit.SECONDS);
        }finally{selected.done.complete(true);try{selected.socket.close();}catch(IOException ignored){}}
    }
    static void pump(SSLSocket in,SSLSocket out){try{byte[] buffer=new byte[65536];for(int n;(n=in.getInputStream().read(buffer))>=0;){out.getOutputStream().write(buffer,0,n);out.getOutputStream().flush();}}catch(IOException ignored){}finally{try{out.shutdownOutput();}catch(IOException ignored){}}}
    void put(String from,Map<String,String> r,SSLSocket socket)throws Exception{
        String id=uuid(r.get("id")),to=r.get("to"),body=r.get("body");validateKey(to);
        if(from.equals(to)||body==null||body.length()>24576||Base64.getDecoder().decode(body).length>18000)throw new IOException("Invalid envelope");
        long now=System.currentTimeMillis(),expiry=Long.parseLong(r.get("expires"));if(expiry>now+WEEK+60000)throw new IOException("Invalid expiry");
        synchronized(mail){String key=from+"-"+id;Properties item=mail.get(key);
            if(item==null){if(mail.size()>=Integer.parseInt(config.getProperty("maxMessages"))||mail.values().stream().filter(v->from.equals(v.getProperty("from"))).count()>=Integer.parseInt(config.getProperty("maxMessagesPerSender")))throw new IOException("Mailbox quota");
                item=new Properties();item.setProperty("from",from);item.setProperty("to",to);item.setProperty("id",id);item.setProperty("expires",""+expiry);nextSequence=Math.incrementExact(nextSequence);item.setProperty("seq",""+nextSequence);item.setProperty("keepUntil",""+(Math.max(now,expiry)+WEEK));item.setProperty("state",expiry<=now?"expired":"queued");if(expiry>now)item.setProperty("body",body);persist(item);item.remove("body");mail.put(key,item);
            }else if(!to.equals(item.getProperty("to")))throw new IOException("ID conflict");
            writeFrame(socket.getOutputStream(),Map.of("op",item.getProperty("state")));
        }
    }
    synchronized void collect(long now)throws IOException{
        devices.entrySet().removeIf(e->now-e.getValue().seen>60000);invites.entrySet().removeIf(e->e.getValue().expiry<now);
        rates.entrySet().removeIf(e->now-e.getValue().start>300000);
        synchronized(mail){Iterator<Properties> it=mail.values().iterator();while(it.hasNext()){Properties item=it.next();if(Long.parseLong(item.getProperty("keepUntil"))<=now){Files.deleteIfExists(record(item));it.remove();continue;}if("queued".equals(item.getProperty("state"))&&Long.parseLong(item.getProperty("expires"))<=now){item.setProperty("state","expired");item.remove("body");persist(item);}}}
    }
    void rate(String id,int limit)throws IOException{if(rates.size()>8192&&!rates.containsKey(id))throw new IOException("Busy");Window w=rates.computeIfAbsent(id,k->new Window());synchronized(w){if(System.currentTimeMillis()-w.start>60000){w.start=System.currentTimeMillis();w.count=0;}if(++w.count>limit)throw new IOException("Rate limit");}}
    Path record(Properties p){return spool.resolve(p.getProperty("from")+"-"+p.getProperty("id")+".properties");}
    List<Properties> pendingFor(String receiver){return mail.values().stream().filter(m->receiver.equals(m.getProperty("to"))&&"queued".equals(m.getProperty("state"))).sorted(Comparator.comparingLong(m->Long.parseLong(m.getProperty("seq",m.getProperty("expires"))))).limit(32).toList();}
    void persist(Properties p)throws IOException{atomic(record(p),p);}
    static String uuid(String id){UUID v=UUID.fromString(id);if(!v.toString().equals(id))throw new IllegalArgumentException("Invalid UUID");return id;}
    static void validateKey(String key){if(key==null||!key.matches("[A-F0-9]{64}"))throw new IllegalArgumentException("Invalid identity");}
    static String hex(byte[] bytes){return HexFormat.of().withUpperCase().formatHex(bytes);}
    static Properties read(Path file)throws IOException{Properties p=new Properties();try(var in=Files.newInputStream(file)){p.load(in);}return p;}
    static void atomic(Path file,Properties p)throws IOException{Path temp=Files.createTempFile(file.getParent(),".write-",".tmp");try{privatePath(temp,false);try(var stream=new FileOutputStream(temp.toFile())){p.store(stream,"Pigeon Relay");stream.getFD().sync();}try{Files.move(temp,file,StandardCopyOption.ATOMIC_MOVE,StandardCopyOption.REPLACE_EXISTING);}catch(AtomicMoveNotSupportedException e){Files.move(temp,file,StandardCopyOption.REPLACE_EXISTING);}}finally{Files.deleteIfExists(temp);}}
    static void privatePath(Path file,boolean directory){try{Files.setPosixFilePermissions(file,PosixFilePermissions.fromString(directory?"rwx------":"rw-------"));}catch(UnsupportedOperationException|IOException ignored){}}
    static Map<String,String> readFrame(InputStream source)throws IOException{
        DataInputStream in=new DataInputStream(source);int size=in.readInt();if(size<4||size>FRAME)throw new IOException("Frame size");byte[] body=in.readNBytes(size);if(body.length!=size)throw new EOFException();
        DataInputStream fields=new DataInputStream(new ByteArrayInputStream(body));int count=fields.readInt();if(count<1||count>32)throw new IOException("Field count");Map<String,String> values=new LinkedHashMap<>();
        for(int i=0;i<count;i++){String key=string(fields,64),value=string(fields,FRAME);if(values.put(key,value)!=null)throw new IOException("Duplicate field");}if(fields.available()!=0)throw new IOException("Trailing bytes");return values;
    }
    static String string(DataInputStream in,int max)throws IOException{int n=in.readInt();if(n<0||n>max||n>in.available())throw new IOException("String size");return StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(in.readNBytes(n))).toString();}
    static void writeFrame(OutputStream target,Map<String,String> fields)throws IOException{ByteArrayOutputStream bytes=new ByteArrayOutputStream();DataOutputStream body=new DataOutputStream(bytes);body.writeInt(fields.size());for(var f:fields.entrySet())for(String text:new String[]{f.getKey(),f.getValue()}){byte[] value=text.getBytes(StandardCharsets.UTF_8);body.writeInt(value.length);body.write(value);}if(bytes.size()>FRAME)throw new IOException("Frame size");DataOutputStream out=new DataOutputStream(target);out.writeInt(bytes.size());bytes.writeTo(out);out.flush();}
    @Override public void close(){closed=true;try{if(server!=null)server.close();}catch(IOException ignored){}cleanup.shutdownNow();workers.shutdownNow();}
    public static void main(String[] args)throws Exception{
        Path directory=Path.of(args.length>0?args[0]:"relay-home");
        try(PigeonRelay relay=new PigeonRelay(directory)){
            if(args.length>1&&args[1].equals("--config-code")){
                String host=args.length>2?args[2]:"127.0.0.1";if(!host.matches("[0-9.]+"))throw new IllegalArgumentException("Provide server IPv4");
                System.out.println("{\"app\":\"pigeon-relay\",\"version\":2,\"host\":\""+host+"\",\"port\":"+relay.config.getProperty("port")+",\"secret\":\""+new String(relay.secret,StandardCharsets.UTF_8).replace("\\","\\\\").replace("\"","\\\"")+"\",\"pin\":\""+relay.pin+"\"}");return;
            }
            if(args.length>1&&args[1].equals("--init")){System.out.println("Initialized "+directory.toAbsolutePath()+"; server certificate="+relay.pin);return;}
            relay.start();Runtime.getRuntime().addShutdownHook(new Thread(relay::close));new CountDownLatch(1).await();
        }
    }
}
