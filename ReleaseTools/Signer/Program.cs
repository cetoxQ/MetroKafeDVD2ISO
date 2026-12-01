using System.Security.Cryptography;

// Güncelleme imzalama aracı (yalnız sürüm yayınlarken kullanılır, programa dahil değildir).
// Özel anahtar depoda DEĞİL, kullanıcı profilinde durur; yedeklenmesi gerekir (kaybolursa imzalı güncelleme çıkarılamaz).
//   keygen            yeni anahtar çifti üretir, açık anahtarı yazdırır (UpdateChecker.PublicKey)
//   sign <dosya>      <dosya>.sig yazar (SHA-256 üzerinden ECDSA P-256, IEEE P1363, base64)
//   verify <dosya>    imzayı açık anahtarla denetler
string keyPath = Environment.GetEnvironmentVariable("MK_SIGNING_KEY")
                 ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".metrokafe", "update-signing.pem");

switch (args.FirstOrDefault())
{
    case "keygen":
        if (File.Exists(keyPath)) { Console.Error.WriteLine($"Anahtar zaten var: {keyPath}"); return 1; }
        Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
            Console.WriteLine($"Özel anahtar: {keyPath}");
            Console.WriteLine($"Açık anahtar: {Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())}");
        }
        return 0;

    case "sign" when args.Length == 2:
        using (var key = ECDsa.Create())
        {
            key.ImportFromPem(File.ReadAllText(keyPath));
            byte[] sig = key.SignData(File.ReadAllBytes(args[1]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            File.WriteAllText(args[1] + ".sig", Convert.ToBase64String(sig));
            Console.WriteLine($"İmza: {args[1]}.sig");
            Console.WriteLine($"Açık anahtar: {Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())}");
        }
        return 0;

    case "verify" when args.Length == 2:
        using (var key = ECDsa.Create())
        {
            key.ImportFromPem(File.ReadAllText(keyPath));
            bool ok = key.VerifyData(File.ReadAllBytes(args[1]), Convert.FromBase64String(File.ReadAllText(args[1] + ".sig").Trim()),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            Console.WriteLine(ok ? "İmza geçerli" : "İMZA GEÇERSİZ");
            return ok ? 0 : 2;
        }

    default:
        Console.Error.WriteLine("Kullanım: Signer keygen | sign <dosya> | verify <dosya>");
        return 1;
}
